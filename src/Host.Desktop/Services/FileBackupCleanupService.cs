using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Tools.BuiltIn;

namespace Host.Desktop.Services;

/// <summary>
/// 文件备份清理编排：构造存活集合 → 忙态互斥 → 调原语 Sweep → 重建索引 → 追加审计事件。
/// 策略与编排在此，文件系统原语在 <see cref="FileBackupVault"/>，协议适配在 SystemBridge。
/// </summary>
public sealed class FileBackupCleanupService
{
    private const string MaintenanceKey = "maintenance:backups";
    private const string EventType = "storage:file-backup-cleaned";

    private readonly StoragePathManager _storage;
    private readonly ISessionRepository _sessionRepository;

    public FileBackupCleanupService(
        StoragePathManager storage,
        ISessionRepository sessionRepository
    )
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _sessionRepository =
            sessionRepository ?? throw new ArgumentNullException(nameof(sessionRepository));
    }

    /// <summary>执行一次清理。dryRun=true 只统计不删。越界参数返回对应错误码。</summary>
    public async Task<FileBackupCleanupReport> CleanupAsync(
        FileBackupCleanupRequest request,
        CancellationToken ct = default
    )
    {
        int retentionDays = request.RetentionDays;
        if (retentionDays < 1 || retentionDays > 3650)
            throw new InvalidOperationException("INVALID_RETENTION_DAYS");

        var gate = WorkspaceDatabaseMaintenance.GetMaintenanceLock(MaintenanceKey);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            throw new InvalidOperationException("STORAGE_MAINTENANCE_BUSY");

        try
        {
            (var liveWorkspaceIds, var liveSessionKeys) = await BuildLiveSetsAsync(ct)
                .ConfigureAwait(false);

            var sweep = await Task.Run(
                    () =>
                        FileBackupVault.Sweep(
                            _storage.CurrentDataRoot,
                            request.Scope,
                            retentionDays,
                            request.DryRun,
                            liveWorkspaceIds,
                            liveSessionKeys,
                            ct
                        ),
                    ct
                )
                .ConfigureAwait(false);

            BackupStore.RebuildIndexAfterSweep(sweep);
            AppendEvent(sweep.Report);
            return sweep.Report;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(HashSet<string> Workspaces, HashSet<string> Sessions)> BuildLiveSetsAsync(
        CancellationToken ct
    )
    {
        var workspaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var wsList = await _sessionRepository
                .LoadWorkspacesIndexAsync(ct)
                .ConfigureAwait(false);
            foreach (var ws in wsList)
            {
                if (string.IsNullOrWhiteSpace(ws.Id))
                    continue;
                workspaces.Add(ws.Id);
                var sessList = await _sessionRepository
                    .LoadSessionsIndexStrictAsync(ws.Id, ct)
                    .ConfigureAwait(false);
                foreach (var sess in sessList)
                {
                    if (string.IsNullOrWhiteSpace(sess.Id))
                        continue;
                    sessions.Add($"{ws.Id}|{sess.Id}");
                }
            }
        }
        catch (Exception ex)
        {
            // 存活集合取失败时退化为空集：所有目录可能被判孤儿，保守起见记录告警。
            try
            {
                HaloLogger.App.Warn($"[FileBackupCleanup] 构建存活集合失败：{ex.GetType().Name}");
            }
            catch
            {
                // 日志失败不影响主流程
            }
        }
        return (workspaces, sessions);
    }

    private void AppendEvent(FileBackupCleanupReport report)
    {
        try
        {
            StorageEventStore.Append(
                _storage,
                EventType,
                new
                {
                    scope = report.Scope.ToString().ToLowerInvariant(),
                    retentionDays = report.RetentionDays,
                    dryRun = report.DryRun,
                    scannedFiles = report.ScannedFiles,
                    matchedFiles = report.MatchedFiles,
                    deletedFiles = report.DeletedFiles,
                    freedBytes = report.FreedBytes,
                    removedOrphanDirs = report.RemovedOrphanDirs,
                    failedEntries = report.FailedEntries,
                },
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            );
        }
        catch
        {
            // 审计写入失败静默（StorageEventStore 既有语义）
        }
    }
}
