using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using CefSharp;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Infrastructure.Config;

namespace Host.Desktop.Bridge;

/// <summary>need21-B02: 资源管理器/外部链接/日志/标题。</summary>
public sealed partial class HostBridgeFacade
{
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> OpenPathInExplorer(
        string targetPath
    )
    {
        try
        {
            var pathToOpen = string.IsNullOrWhiteSpace(targetPath)
                ? _storageManager.CurrentDataRoot
                : Path.GetFullPath(targetPath);

            if (File.Exists(pathToOpen))
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{pathToOpen}\"",
                        UseShellExecute = true
                    }
                );
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true)
                );
            }

            if (!Directory.Exists(pathToOpen))
            {
                Directory.CreateDirectory(pathToOpen);
            }

            Process.Start(
                new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{pathToOpen}\"",
                    UseShellExecute = true
                }
            );

            return Task.FromResult(HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true));
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"OpenPathInExplorer failed for '{targetPath}'", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                    "OPEN_EXPLORER_ERROR",
                    ex.Message
                )
            );
        }
    }

    /// <summary>
    /// 聊天 markdown 链接统一出口：http(s) 交系统默认浏览器，本地路径交 explorer 定位，永不在 CEF 主帧内导航。
    /// 安全铁律：文件一律 explorer /select 定位，绝不 UseShellExecute 直接打开（防模型输出的 exe/bat 被执行）。
    /// </summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> OpenExternalLink(
        string href,
        string? workspaceRoot = null
    )
    {
        try
        {
            string link = (href ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(link))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail("EMPTY_LINK", "链接为空")
                );
            }
            // 防护：拒绝 javascript:/data:/vbscript: 等可执行伪协议
            if (
                link.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || link.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                || link.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
            )
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                        "BLOCKED_SCHEME",
                        "该链接协议不允许打开"
                    )
                );
            }
            if (
                link.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            )
            {
                Process.Start(new ProcessStartInfo { FileName = link, UseShellExecute = true });
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true, "已交系统浏览器打开")
                );
            }
            // 本地路径：支持 file:/// 与绝对/工作区相对路径，统一落到 explorer 定位
            string candidate = link;
            if (candidate.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    candidate = new Uri(candidate).LocalPath;
                }
                catch
                {
                    return Task.FromResult(
                        HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                            "BAD_FILE_URL",
                            "文件链接格式非法"
                        )
                    );
                }
            }
            string fullPath;
            try
            {
                fullPath = HaloAgent.Tools.Safety.PathSafetyValidator.ResolveWorkspacePath(
                    workspaceRoot ?? string.Empty,
                    candidate
                );
            }
            catch (Exception ex)
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                        "BAD_PATH",
                        "路径无法解析：" + ex.Message
                    )
                );
            }
            if (File.Exists(fullPath))
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{fullPath}\"",
                        UseShellExecute = true
                    }
                );
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true, "已在资源管理器中定位文件")
                );
            }
            if (Directory.Exists(fullPath))
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{fullPath}\"",
                        UseShellExecute = true
                    }
                );
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true, "已在资源管理器中打开目录")
                );
            }
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                    "PATH_NOT_FOUND",
                    $"本地路径不存在：'{fullPath}'"
                )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"OpenExternalLink failed for '{href}'", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail("OPEN_LINK_ERROR", ex.Message)
            );
        }
    }

    /// <summary>
    /// 附件清理入口（只统计不删为默认，避免误删）。
    /// 只清附件文件与空目录，不触碰消息与时间轴数据。
    /// `workspaceId` 非空时只清该工作区会话附件（不动全局 blob 区），`deleteAll` 控制是否全清；
    /// 非 scoped 时由 `includeGlobalBlobs` / `includeSessionAttachments` 决定扫描范围。
    /// </summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<string>> CleanupImageAttachments(
        int retentionDays = 30,
        bool dryRun = true,
        string? workspaceId = null,
        bool deleteAll = false,
        bool includeGlobalBlobs = true,
        bool includeSessionAttachments = true
    )
    {
        try
        {
            int days = Math.Clamp(retentionDays, 1, 3650);
            var report = ImageAttachmentCleanup.CleanupAttachments(
                _storageManager.CurrentDataRoot,
                dryRun: dryRun,
                retentionDays: days,
                workspaceId: workspaceId,
                deleteAll: deleteAll,
                includeGlobalBlobs: includeGlobalBlobs,
                includeSessionAttachments: includeSessionAttachments
            );
            string payload = JsonSerializer.Serialize(
                report,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }
            );
            string scopeText = !string.IsNullOrWhiteSpace(workspaceId)
                ? $"工作区 {workspaceId} 的会话附件"
                : includeGlobalBlobs && !includeSessionAttachments
                    ? "全局 blob 区"
                    : includeSessionAttachments
                        ? "全局 blob 区与会话附件区"
                        : "空作用域";
            string msg = dryRun
                ? $"统计完成：{scopeText}共 {report.ScannedFiles} 个附件（{report.ScannedBytes} 字节），其中 {report.ExpiredFiles} 个待清理（{report.ExpiredBytes} 字节{(deleteAll ? "，全清模式" : $"，超过 {days} 天")}），未删除。"
                : deleteAll
                    ? $"清理完成：{scopeText}删除 {report.DeletedFiles} 个附件，释放 {report.ExpiredBytes} 字节。"
                    : $"清理完成：{scopeText}删除 {report.DeletedFiles} 个超期附件，释放 {report.ExpiredBytes} 字节。";
            HaloLogger.App.Info(
                $"[HostBridge] CleanupImageAttachments dryRun={dryRun} days={days} "
                    + $"workspaceId={workspaceId ?? "-"} deleteAll={deleteAll} "
                    + $"includeGlobalBlobs={includeGlobalBlobs} includeSessionAttachments={includeSessionAttachments}"
            );
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<string>.Success(payload, msg)
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("CleanupImageAttachments failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<string>.Fail(
                    "ATTACHMENT_CLEANUP_ERROR",
                    ex.Message
                )
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<int>> CleanupExpiredLogs(
        int retentionDays = 14
    )
    {
        try
        {
            var effectiveDays = Math.Clamp(retentionDays, 1, 365);
            var settings = _storageManager.LoadAppSettings();
            settings.LogRetentionDays = effectiveDays;
            await _storageManager.SaveAppSettingsAsync(settings).ConfigureAwait(false);

            var deleted = HaloLogger.CleanupExpiredLogs(effectiveDays);
            HaloLogger.App.Info(
                $"Manual log cleanup executed (retentionDays={effectiveDays}, deleted={deleted})."
            );
            await HaloLogger.FlushAsync().ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<int>.Success(
                deleted,
                $"清理完成，共移除 {deleted} 个过期日志文件。"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("CleanupExpiredLogs failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<int>.Fail(
                "LOG_CLEANUP_ERROR",
                ex.Message
            );
        }
    }

    /// <summary>
    /// 只设置日志保留天数并持久化，不触发任何文件删除（与手动清理解耦）。
    /// </summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<int>> SetLogRetentionDays(
        int retentionDays
    )
    {
        try
        {
            var days = Math.Clamp(retentionDays, 1, 365);
            var settings = _storageManager.LoadAppSettings();
            settings.LogRetentionDays = days;
            await _storageManager.SaveAppSettingsAsync(settings).ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<int>.Success(
                days,
                $"日志保留天数已设为 {days} 天。"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SetLogRetentionDays failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<int>.Fail(
                "LOG_RETENTION_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> WriteDiagnosticLog(
        string channel,
        string message
    )
    {
        try
        {
            var normalized = (channel ?? "app").Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "llm":
                    HaloLogger.Llm.Info(message);
                    break;
                case "tool":
                    HaloLogger.Tool.Info(message);
                    break;
                default:
                    HaloLogger.App.Info(message);
                    break;
            }

            await HaloLogger.FlushAsync().ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true);
        }
        catch (Exception ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                "LOG_WRITE_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> SetWindowTitle(string title)
    {
        try
        {
            await InvokeOnUiThreadAsync(() =>
                {
                    if (_mainForm != null && !_mainForm.IsDisposed)
                    {
                        _mainForm.Text = string.IsNullOrWhiteSpace(title)
                            ? "Halo-Agent Desktop"
                            : title;
                    }
                    return true;
                })
                .ConfigureAwait(false);

            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true);
        }
        catch (Exception ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                "WINDOW_TITLE_ERROR",
                ex.Message
            );
        }
    }

    // =========================================================================
    // Stage 02: 全局网络代理中枢 (ProxyHub) 与多服务商配置引擎 IPC 接口
    // =========================================================================


    /// <summary>need10-02：打开文件夹。查到 DirPath 后复用 OpenPathInExplorer 打开目录；查不到 → SKILL_NOT_FOUND。</summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<bool>> OpenSkillMemoryFolder(
        string kind,
        string scope,
        string name,
        string? workspaceId
    )
    {
        try
        {
            var k = ParseSkillKind(kind);
            string s = (scope ?? string.Empty).Trim().ToLowerInvariant();
            if (s != "global" && s != "project")
                return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                    "SKILL_VALIDATION",
                    $"打开文件夹 scope 须为 global|project（收到 '{scope}'）。"
                );
            string? wsRoot = await ResolveWorkspaceRootAsync(workspaceId).ConfigureAwait(false);
            var sc = s == "global" ? SkillMemoryScope.Global : SkillMemoryScope.Project;
            SkillMemoryEntry? entry;
            try
            {
                entry = SkillMemoryServiceInternal.Get(sc, k, name ?? string.Empty, wsRoot);
            }
            catch (SkillMemoryValidationException vex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(vex.Code, vex.Message);
            }
            if (entry == null || !Directory.Exists(entry.DirPath))
                return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                    "SKILL_NOT_FOUND",
                    $"条目不存在：{(name ?? string.Empty).Trim()}。"
                );
            var res = await OpenPathInExplorer(entry.DirPath).ConfigureAwait(false);
            if (!res.Ok)
                return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                    res.Code ?? "OPEN_EXPLORER_ERROR",
                    res.Message ?? "打开文件夹失败"
                );
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Success(true);
        }
        catch (SkillMemoryValidationException vex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(vex.Code, vex.Message);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("OpenSkillMemoryFolder failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<bool>.Fail(
                "SKILL_BRIDGE_ERROR",
                ex.Message
            );
        }
    }
}
