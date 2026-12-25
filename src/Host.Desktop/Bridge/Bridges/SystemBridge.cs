using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using CefSharp;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;
using Host.Desktop.Infrastructure.Config;

namespace Host.Desktop.Bridge;

/// <summary>need21-B02: 系统信息/存储配置。</summary>
public sealed partial class HostBridgeFacade
{
    private OrphanWorkspaceHistoryService? _orphanHistoryService;
    private OrphanWorkspaceHistoryScanner? _orphanHistoryScanner;

    private OrphanWorkspaceHistoryService OrphanHistoryService =>
        _orphanHistoryService ??= new OrphanWorkspaceHistoryService(
            _storageManager,
            _sessionRepository,
            id => _subCoordinator?.CancelTree(id)
        );

    private OrphanWorkspaceHistoryScanner OrphanHistoryScanner =>
        _orphanHistoryScanner ??= new OrphanWorkspaceHistoryScanner(
            _storageManager,
            _sessionRepository,
            OrphanHistoryService
        );

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<SystemRuntimeInfo>> GetSystemInfo()
    {
        try
        {
            var osVer = Environment.OSVersion.Version;
            var isWin7 = osVer.Major == 6 && osVer.Minor == 1;
            var cefVersion = typeof(Cef).Assembly.GetName().Version?.ToString() ?? "109.1.110";

            var info = new SystemRuntimeInfo
            {
                OsDescription = RuntimeInformation.OSDescription,
                OsVersionString = Environment.OSVersion.VersionString,
                IsWin7 = isWin7,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                DotnetVersion = RuntimeInformation.FrameworkDescription,
                CefSharpVersion = cefVersion,
                CurrentDataRoot = _storageManager.CurrentDataRoot,
                BootstrapFilePath = _storageManager.BootstrapFilePath,
                LogsDirectory = _storageManager.LogsDirectory,
                GpuAccelerationDisabled = _gpuDisabled,
                TlsProtocols = ServicePointManager.SecurityProtocol.ToString()
            };

            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<SystemRuntimeInfo>.Success(info)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetSystemInfo failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<SystemRuntimeInfo>.Fail(
                    "SYS_INFO_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageConfigInfo>> GetStorageConfig()
    {
        try
        {
            var config = _storageManager.GetStorageConfigInfo();
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<StorageConfigInfo>.Success(config)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetStorageConfig failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<StorageConfigInfo>.Fail(
                    "STORAGE_CONFIG_ERROR",
                    ex.Message
                )
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageBreakdown>> GetStorageBreakdown()
    {
        try
        {
            var breakdown = _storageManager.GetStorageBreakdown();
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<StorageBreakdown>.Success(breakdown)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetStorageBreakdown failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<StorageBreakdown>.Fail(
                    "STORAGE_BREAKDOWN_ERROR",
                    ex.Message
                )
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryScanResult>> ScanOrphanWorkspaceHistory()
    {
        try
        {
            var result = await OrphanHistoryScanner.ScanAsync().ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryScanResult>.Success(
                result
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ScanOrphanWorkspaceHistory failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryScanResult>.Fail(
                "ORPHAN_SCAN_FAILED",
                ex.Message
            );
        }
    }

    /// <summary>删除未登记历史库目录：只删数据根 sessions/&lt;id&gt;，不可恢复，不动索引与项目盘。</summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryDeleteResult>> DeleteOrphanWorkspaceHistory(
        string workspaceId
    )
    {
        try
        {
            var result = await OrphanHistoryService
                .DeleteAsync(workspaceId?.Trim() ?? string.Empty)
                .ConfigureAwait(false);
            if (!string.IsNullOrEmpty(result.ErrorCode))
                return new HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryDeleteResult>
                {
                    Ok = false,
                    Code = result.ErrorCode,
                    Message = result.Message ?? result.ErrorCode,
                    Data = result
                };

            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryDeleteResult>.Success(
                result,
                result.AlreadyAbsent ? "历史库已不存在" : "孤儿历史库已删除，不可恢复"
            );
        }
        catch (OperationCanceledException)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryDeleteResult>.Fail(
                "DELETE_CANCELLED",
                "操作已取消"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("DeleteOrphanWorkspaceHistory failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistoryDeleteResult>.Fail(
                "ORPHAN_DELETE_FAILED",
                ex.Message
            );
        }
    }

    /// <summary>按工作区静默启动提示：days 为 0 时清除静默，1/7/30 天按预设静默。</summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistorySnoozeResult>> SnoozeOrphanWorkspaceHistory(
        string workspaceId,
        int days
    )
    {
        string wsId = workspaceId?.Trim() ?? string.Empty;
        if (!OrphanWorkspaceHistoryService.IsValidWorkspaceId(wsId))
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistorySnoozeResult>.Fail(
                "INVALID_WORKSPACE_ID",
                "工作区 ID 不合法"
            );
        if (days is not (0 or 1 or 7 or 30))
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistorySnoozeResult>.Fail(
                "INVALID_SNOOZE_DAYS",
                "静默天数只支持 0、1、7、30"
            );

        try
        {
            var result = await OrphanHistoryService.SnoozeAsync(wsId, days).ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistorySnoozeResult>.Success(
                result,
                days == 0 ? "已清除静默" : $"已静默 {days} 天"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SnoozeOrphanWorkspaceHistory failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<OrphanWorkspaceHistorySnoozeResult>.Fail(
                "ORPHAN_SNOOZE_FAILED",
                ex.Message
            );
        }
    }

    /// <summary>
    /// 手动压实工作区历史库：忙时拒绝，不破坏原库与旧备份；压实前 UI 应提示先备份。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>> CompactWorkspaceHistory(
        string workspaceId
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>.Fail(
                "INVALID_WORKSPACE_ID",
                "工作区 ID 不能为空"
            );

        try
        {
            var result = await StorageMaintenance
                .CompactWorkspaceHistoryAsync(workspaceId.Trim())
                .ConfigureAwait(false);
            if (!result.Success)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>.Fail(
                    result.ErrorCode ?? "COMPACTION_FAILED",
                    CompactionErrorMessage(result.ErrorCode)
                );
            }

            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>.Success(
                result,
                result.ReclaimedBytes > 0
                    ? $"历史库压实完成，已回收 {result.ReclaimedBytes} 字节"
                    : "历史库压实完成，无可回收空间"
            );
        }
        catch (OperationCanceledException)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>.Fail(
                "DELETE_CANCELLED",
                "操作已取消"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error(
                $"CompactWorkspaceHistory failed for workspace '{workspaceId}'",
                ex
            );
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceCompactionResult>.Fail(
                "COMPACTION_FAILED",
                CompactionErrorMessage("COMPACTION_FAILED")
            );
        }
    }

    /// <summary>手动清理工作区历史库备份：只删 .bak 与残留 tmp，主库与 WAL/SHM 永不触碰。</summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>> DeleteWorkspaceBackup(
        string workspaceId
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>.Fail(
                "INVALID_WORKSPACE_ID",
                "工作区 ID 不能为空"
            );

        try
        {
            var result = await StorageMaintenance
                .DeleteWorkspaceBackupAsync(workspaceId.Trim())
                .ConfigureAwait(false);
            if (!result.Success)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>.Fail(
                    result.ErrorCode ?? "BACKUP_DELETE_FAILED",
                    BackupCleanupErrorMessage(result.ErrorCode)
                );
            }

            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>.Success(
                result,
                result.BackupExisted ? $"历史库备份已清理，已释放 {result.FreedBytes} 字节" : "历史库备份不存在，无需清理"
            );
        }
        catch (OperationCanceledException)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>.Fail(
                "DELETE_CANCELLED",
                "操作已取消"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"DeleteWorkspaceBackup failed for workspace '{workspaceId}'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<WorkspaceBackupCleanupResult>.Fail(
                "BACKUP_DELETE_FAILED",
                BackupCleanupErrorMessage("BACKUP_DELETE_FAILED")
            );
        }
    }

    /// <summary>一键清空工具备份目录内容（保留 backups 目录骨架）。</summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>> CleanupAllToolBackups(
        CancellationToken ct = default
    )
    {
        try
        {
            var result = BackupStore.CleanupAll(_storageManager.CurrentDataRoot, ct);
            if (!result.Success)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                        result.ErrorCode ?? "BACKUP_DELETE_FAILED",
                        BackupCleanupErrorMessage(result.ErrorCode)
                    )
                );
            }

            var message =
                result.DeletedCount > 0
                    ? $"已清理 {result.DeletedCount} 个备份，释放 {result.FreedBytes} 字节"
                    : "没有可清理的工具备份";
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Success(
                    result,
                    message
                )
            );
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                    "DELETE_CANCELLED",
                    "操作已取消"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("CleanupAllToolBackups failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                    "BACKUP_DELETE_FAILED",
                    BackupCleanupErrorMessage("BACKUP_DELETE_FAILED")
                )
            );
        }
    }

    /// <summary>按 mtime 清理早于保留期的工具备份（保留天数 1..365）。</summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>> CleanupExpiredToolBackups(
        int retentionDays,
        CancellationToken ct = default
    )
    {
        if (retentionDays < 1 || retentionDays > 365)
        {
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                    "INVALID_RETENTION_DAYS",
                    "保留天数必须在 1 到 365 之间"
                )
            );
        }

        try
        {
            var result = BackupStore.CleanupOlderThan(
                _storageManager.CurrentDataRoot,
                retentionDays,
                ct
            );
            if (!result.Success)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                        result.ErrorCode ?? "BACKUP_DELETE_FAILED",
                        BackupCleanupErrorMessage(result.ErrorCode)
                    )
                );
            }

            var message =
                result.DeletedCount > 0
                    ? $"已清理 {result.DeletedCount} 个过期备份，释放 {result.FreedBytes} 字节"
                    : "没有可清理的过期工具备份";
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Success(
                    result,
                    message
                )
            );
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                    "DELETE_CANCELLED",
                    "操作已取消"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("CleanupExpiredToolBackups failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<BackupCleanupResult>.Fail(
                    "BACKUP_DELETE_FAILED",
                    BackupCleanupErrorMessage("BACKUP_DELETE_FAILED")
                )
            );
        }
    }

    private static string CompactionErrorMessage(string? code) =>
        code switch
        {
            "INVALID_WORKSPACE_ID" => "工作区 ID 不合法",
            "DATABASE_NOT_FOUND" => "历史库不存在，无需压实",
            "WORKSPACE_BUSY" => "工作区正在执行其他操作，请稍后重试",
            "SESSION_BUSY" => "会话正在生成或执行历史操作，请稍后重试",
            "HISTORY_OPERATION_IN_PROGRESS" => "会话正在执行其他历史操作，请稍后重试",
            "STORAGE_MAINTENANCE_BUSY" => "存储维护正在进行，请稍后重试",
            "CHECKPOINT_BUSY" => "存储正忙，请稍后重试",
            "DATABASE_BUSY" => "数据库正忙，请稍后重试",
            "INSUFFICIENT_DISK_SPACE" => "磁盘空间不足，无法执行压实",
            "DELETE_CANCELLED" => "操作已取消",
            _ => "历史库压实失败，请查看日志后重试",
        };

    private static string BackupCleanupErrorMessage(string? code) =>
        code switch
        {
            "INVALID_WORKSPACE_ID" => "工作区 ID 不合法",
            "WORKSPACE_BUSY" => "工作区正在执行其他操作，请稍后重试",
            "SESSION_BUSY" => "会话正在生成或执行历史操作，请稍后重试",
            "HISTORY_OPERATION_IN_PROGRESS" => "会话正在执行其他历史操作，请稍后重试",
            "STORAGE_MAINTENANCE_BUSY" => "存储维护正在进行，请稍后重试",
            "BACKUP_DELETE_FAILED" => "备份删除失败，文件可能被占用",
            "DELETE_CANCELLED" => "操作已取消",
            "INVALID_RETENTION_DAYS" => "保留天数不合法",
            "BACKUP_DIR_MISSING" => "备份目录不存在，无需清理",
            "BACKUP_PARTIAL_FAILED" => "部分备份被占用未删除，可稍后重试",
            _ => "备份清理失败，请查看日志后重试",
        };

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<
        List<StorageEventDto>
    >> GetRecentHostEvents(int limit = 20)
    {
        try
        {
            var events = StorageEventStore.ReadRecent(_storageManager, Math.Clamp(limit, 1, 200));
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<List<StorageEventDto>>.Success(events)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetRecentHostEvents failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<List<StorageEventDto>>.Fail(
                    "STORAGE_EVENTS_ERROR",
                    ex.Message
                )
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageValidationResult>> ValidateStoragePath(
        string targetPath
    )
    {
        try
        {
            var result = await _storageManager
                .ValidateTargetRootPathAsync(targetPath)
                .ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<StorageValidationResult>.Success(
                result,
                result.Message
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"ValidateStoragePath failed for '{targetPath}'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<StorageValidationResult>.Fail(
                "STORAGE_VALIDATE_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<string?>> SelectFolderDialog(
        string? initialPath = null
    )
    {
        try
        {
            var selected = await InvokeOnUiThreadAsync<string?>(() =>
                {
                    using var dialog = new FolderBrowserDialog
                    {
                        Description = "选择 Halo-Agent 数据与日志根目录",
                        UseDescriptionForTitle = true,
                        ShowNewFolderButton = true,
                        SelectedPath =
                            !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                                ? initialPath
                                : _storageManager.CurrentDataRoot
                    };

                    var result =
                        _mainForm != null ? dialog.ShowDialog(_mainForm) : dialog.ShowDialog();

                    return
                        result == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath)
                        ? dialog.SelectedPath
                        : null;
                })
                .ConfigureAwait(false);

            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Success(selected);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SelectFolderDialog failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Fail(
                "FOLDER_DIALOG_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageMigrationResult>> ChangeStoragePath(
        string newPath,
        bool migrateData = true
    )
    {
        try
        {
            var result = await _storageManager
                .ChangeDataRootAsync(
                    newPath,
                    migrateData,
                    onProgress: (percent, message) =>
                    {
                        var progressPayload = new
                        {
                            percent,
                            message,
                            targetPath = newPath
                        };
                        JsEventDispatcher.Publish("storage:migration-progress", progressPayload);
                        StorageEventStore.Append(
                            _storageManager,
                            "storage:migration-progress",
                            progressPayload,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        );
                    }
                )
                .ConfigureAwait(false);

            if (!result.Success)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<StorageMigrationResult>.Fail(
                    "STORAGE_CHANGE_FAILED",
                    result.Message
                );
            }

            // 新目录切换成功后，确保新目录下的 network.json 与 providers.json 已初始化并同步至网络工厂
            // need08：新目录切换成功后，确保 agent.json 已初始化
            try
            {
                _agentConfigService.EnsureInitialized();
            }
            catch { }
            try
            {
                _providerConfigService?.EnsureInitialized();
            }
            catch { }
            try
            {
                _promptConfigService.EnsureInitialized();
            }
            catch { }

            var changePayload = new
            {
                oldDataRootPath = result.OldDataRootPath,
                newDataRootPath = result.NewDataRootPath,
                migratedData = result.MigratedData,
                migratedFileCount = result.MigratedFileCount
            };
            JsEventDispatcher.Publish("storage:changed", changePayload);
            StorageEventStore.Append(
                _storageManager,
                "storage:changed",
                changePayload,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            );

            return HaloAgent.Bridge.Contracts.BridgeResponse<StorageMigrationResult>.Success(
                result,
                result.Message
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"ChangeStoragePath failed for '{newPath}'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<StorageMigrationResult>.Fail(
                "STORAGE_CHANGE_EXCEPTION",
                ex.Message
            );
        }
    }

    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<StorageMigrationResult>> ResetStoragePathToDefault(
        bool migrateData = true
    )
    {
        return ChangeStoragePath(_storageManager.DefaultDataRootPath, migrateData);
    }
}
