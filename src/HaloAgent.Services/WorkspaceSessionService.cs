using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;

namespace HaloAgent.Services;

/// <summary>
/// 工作区与会话领域服务实现
/// </summary>
public sealed partial class WorkspaceSessionService : IWorkspaceSessionService
{
    private readonly ISessionRepository _sessionRepository;
    private readonly SessionOperationCoordinator _operationCoordinator;
    private readonly WorkspaceLifecycleGate _lifecycleGate;
    private readonly Action<string>? _cancelSessionTree;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionAppendLocks = new();

    public WorkspaceSessionService(
        ISessionRepository sessionRepository,
        SessionOperationCoordinator? operationCoordinator = null,
        WorkspaceLifecycleGate? lifecycleGate = null,
        Action<string>? cancelSessionTree = null
    )
    {
        _sessionRepository =
            sessionRepository ?? throw new ArgumentNullException(nameof(sessionRepository));
        _operationCoordinator = operationCoordinator ?? SessionOperationCoordinator.Shared;
        _lifecycleGate = lifecycleGate ?? WorkspaceLifecycleGate.Shared;
        _cancelSessionTree = cancelSessionTree;
    }

    public SessionOperationCoordinator OperationCoordinator => _operationCoordinator;

    internal WorkspaceLifecycleGate LifecycleGate => _lifecycleGate;

    public IDisposable? TryAcquireWorkspaceSharedLease(string workspaceId) =>
        _lifecycleGate.TryAcquireShared(workspaceId);

    /// <summary>直接调用领域服务时也必须经过统一协调器，不能旁路。</summary>
    internal SessionOperationLease AcquireHistoryLease(string workspaceId, string sessionId)
    {
        if (
            !_operationCoordinator.TryAcquire(
                workspaceId,
                sessionId,
                SessionOperationKind.History,
                out var lease
            )
        )
            throw new InvalidOperationException("HISTORY_OPERATION_IN_PROGRESS");
        return lease!;
    }

    /// <summary>need05-03：供压缩服务做备份/原子重写（调用方须持有追加锁）。</summary>
    public ISessionRepository SessionRepository => _sessionRepository;

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        string fullPath = Path.GetFullPath(path.Trim());
        string normalized = fullPath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar
        );
        if (string.IsNullOrEmpty(normalized) || normalized.EndsWith(':'))
        {
            normalized += Path.DirectorySeparatorChar;
        }
        return normalized;
    }

    public async Task<List<WorkspaceInfo>> GetAllWorkspacesAsync(CancellationToken ct = default)
    {
        var list = await _sessionRepository.LoadWorkspacesIndexAsync(ct).ConfigureAwait(false);
        return list.OrderByDescending(w => w.IsPinned)
            .ThenByDescending(w => w.LastOpenedAtUtc)
            .ToList();
    }

    public async Task<WorkspaceInfo?> GetWorkspaceAsync(
        string workspaceId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return null;
        var list = await _sessionRepository.LoadWorkspacesIndexAsync(ct).ConfigureAwait(false);
        return list.FirstOrDefault(w =>
            string.Equals(w.Id, workspaceId, StringComparison.OrdinalIgnoreCase)
        );
    }

    public async Task<WorkspaceInfo> AddOrUpdateWorkspaceAsync(
        string rootPath,
        string? customName = null,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("Workspace root path cannot be empty.", nameof(rootPath));
        }

        string normalizedPath = NormalizePath(rootPath);
        WorkspaceInfo? target = null;
        bool created = false;
        await _sessionRepository
            .MutateWorkspacesIndexAsync(
                list =>
                {
                    // 按不区分大小写检查是否已存在；读-改-写在同一把全局索引锁内完成。
                    var existing = list.FirstOrDefault(w =>
                        string.Equals(
                            NormalizePath(w.RootPath),
                            normalizedPath,
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                    if (existing != null)
                    {
                        existing.LastOpenedAtUtc = DateTime.UtcNow;
                        if (!string.IsNullOrWhiteSpace(customName))
                            existing.Name = customName.Trim();
                        target = existing;
                        return null;
                    }

                    string name = !string.IsNullOrWhiteSpace(customName)
                        ? customName.Trim()
                        : Path.GetFileName(
                            normalizedPath.TrimEnd(
                                Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar
                            )
                        );
                    if (string.IsNullOrWhiteSpace(name))
                        name = normalizedPath;

                    var newWorkspace = new WorkspaceInfo
                    {
                        Name = name,
                        RootPath = normalizedPath,
                        WorkspaceHash = HeaderVariableResolver.ComputeDeterministicHash16(
                            normalizedPath
                        ),
                        CreatedAtUtc = DateTime.UtcNow,
                        LastOpenedAtUtc = DateTime.UtcNow,
                    };
                    list.Add(newWorkspace);
                    target = newWorkspace;
                    created = true;
                    return null;
                },
                ct
            )
            .ConfigureAwait(false);

        var workspace =
            target ?? throw new InvalidOperationException("WORKSPACE_INDEX_WRITE_FAILED");
        if (created)
        {
            // 若该工作区下尚无会话，自动初始化首个会话
            var sessions = await _sessionRepository
                .LoadSessionsIndexAsync(workspace.Id, ct)
                .ConfigureAwait(false);
            if (sessions.Count == 0)
                await CreateSessionAsync(workspace.Id, "新建会话", ct: ct).ConfigureAwait(false);
        }

        // 新建工作区后建空 .haloagent/skills|memory（失败只 Warn，不阻塞绑定）
        TryEnsureProjectSkillMemory(normalizedPath);
        return workspace;
    }

    /// <summary>need09-01：AddWorkspace 后自动建 Project 空域；失败只 Warn。容忍 .haloagent 不存在视为空域。</summary>
    private static void TryEnsureProjectSkillMemory(string normalizedPath)
    {
        try
        {
            SkillMemoryService.EnsureProjectInitializedStatic(normalizedPath);
        }
        catch (Exception ex)
        {
            try
            {
                HaloLogger.App.Warn($"[Workspace] .haloagent 初始化失败已忽略：{normalizedPath}", ex);
            }
            catch
            { /* 日志失败也不阻塞 */
            }
        }
    }

    /// <summary>别名长度上限（界面单行展示用；超长截断而非报错）。</summary>
    private const int MaxWorkspaceAliasLength = 40;

    /// <summary>
    /// 设置/清除工作区别名。只写 Alias 一个字段；Name（提示词/请求头数据源）保持不动。
    /// </summary>
    public async Task<WorkspaceInfo?> SetWorkspaceAliasAsync(
        string workspaceId,
        string? alias,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return null;

        string trimmed = (alias ?? string.Empty).Trim();
        if (trimmed.Length > MaxWorkspaceAliasLength)
            trimmed = trimmed[..MaxWorkspaceAliasLength];
        string? nextAlias = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        WorkspaceInfo? updated = null;

        await _sessionRepository
            .MutateWorkspacesIndexAsync(
                list =>
                {
                    var ws = list.FirstOrDefault(w =>
                        string.Equals(w.Id, workspaceId.Trim(), StringComparison.OrdinalIgnoreCase)
                    );
                    if (ws == null)
                        return null;
                    // 空白 = 清除别名（回退显示 Name）；同时清理历史误存的空串
                    ws.Alias = nextAlias;
                    updated = ws;
                    return null;
                },
                ct
            )
            .ConfigureAwait(false);
        return updated;
    }

    /// <summary>
    /// need09-01：移除工作区仅解绑 + 可选删会话物理目录；.haloagent/ 归项目所有，随项目文件夹走，永不删除。
    /// </summary>
    public async Task<bool> RemoveWorkspaceAsync(
        string workspaceId,
        bool deletePhysicalSessionFolder = true,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return false;
        WorkspaceInfo? removed = null;
        await _sessionRepository
            .MutateWorkspacesIndexAsync(
                list =>
                {
                    removed = list.FirstOrDefault(w =>
                        string.Equals(w.Id, workspaceId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (removed != null)
                        list.Remove(removed);
                    return removed;
                },
                ct
            )
            .ConfigureAwait(false);
        if (removed != null)
        {
            if (deletePhysicalSessionFolder)
            {
                // 注意：仅删数据根下的会话物理目录，不碰工作区 RootPath 下的 .haloagent/。
                await _sessionRepository
                    .DeleteWorkspaceDirectoryAsync(workspaceId, ct)
                    .ConfigureAwait(false);
            }
            return true;
        }
        return false;
    }

    public async Task<bool> SetWorkspacePreferenceAsync(
        string workspaceId,
        string? providerId,
        string? modelId,
        CancellationToken ct = default
    )
    {
        bool updated = false;
        await _sessionRepository
            .MutateWorkspacesIndexAsync(
                list =>
                {
                    var ws = list.FirstOrDefault(w =>
                        string.Equals(w.Id, workspaceId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (ws == null)
                        return null;
                    ws.DefaultProviderId = providerId;
                    ws.DefaultModelId = modelId;
                    updated = true;
                    return null;
                },
                ct
            )
            .ConfigureAwait(false);
        return updated;
    }

    public async Task<bool> TouchWorkspaceAsync(string workspaceId, CancellationToken ct = default)
    {
        bool updated = false;
        await _sessionRepository
            .MutateWorkspacesIndexAsync(
                list =>
                {
                    var ws = list.FirstOrDefault(w =>
                        string.Equals(w.Id, workspaceId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (ws == null)
                        return null;
                    ws.LastOpenedAtUtc = DateTime.UtcNow;
                    updated = true;
                    return null;
                },
                ct
            )
            .ConfigureAwait(false);
        return updated;
    }

    public async Task<List<SessionMetadata>> GetSessionsByWorkspaceAsync(
        string workspaceId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
            return new List<SessionMetadata>();
        var sessions = await _sessionRepository
            .LoadSessionsIndexAsync(workspaceId, ct)
            .ConfigureAwait(false);
        return sessions
            .Where(s => !string.Equals(s.AgentRole, "sub", StringComparison.OrdinalIgnoreCase))
            .Where(s => s.DeletedAtUtc == null)
            .OrderByDescending(s => s.IsPinned)
            .ThenByDescending(s => s.UpdatedAtUtc)
            .ToList();
    }

    public Task<SessionMetadata> CreateSessionAsync(
        string workspaceId,
        string? title = null,
        string? providerId = null,
        string? modelId = null,
        CancellationToken ct = default
    ) =>
        CreateSubSessionAsync(
            workspaceId,
            title,
            providerId,
            modelId,
            parentSessionId: null,
            agentRole: "main",
            subLabel: null,
            createdByCallId: null,
            taskPrompt: null,
            ct
        );

    /// <summary>need13：建子会话（扁平寄宿 sessions/&lt;ws&gt;/&lt;subId&gt;；父子只靠 index ParentSessionId）。</summary>
    public async Task<SessionMetadata> CreateSubSessionAsync(
        string workspaceId,
        string? title,
        string? providerId,
        string? modelId,
        string? parentSessionId,
        string agentRole,
        string? subLabel,
        string? createdByCallId,
        string? taskPrompt,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("Workspace ID cannot be empty.", nameof(workspaceId));
        }

        using var workspaceLease =
            TryAcquireWorkspaceSharedLease(workspaceId)
            ?? throw new InvalidOperationException("WORKSPACE_BUSY");

        string role = string.Equals(agentRole, "sub", StringComparison.OrdinalIgnoreCase)
            ? "sub"
            : "main";
        bool isSub = string.Equals(role, "sub", StringComparison.Ordinal);
        string sessionId = $"sess_{DateTime.UtcNow:yyyyMMdd}_{Guid.NewGuid():N}"[..22];
        string sessionHash = HeaderVariableResolver.ComputeDeterministicHash16(
            $"{workspaceId}:{sessionId}"
        );

        string label = (subLabel ?? string.Empty).Trim();
        if (label.Length > 20)
            label = label[..20];
        string task = taskPrompt ?? string.Empty;
        string taskIdx = task.Length > 2000 ? task[..2000] : task;
        string resolvedTitle;
        if (isSub)
        {
            string seed = !string.IsNullOrWhiteSpace(label)
                ? label
                : (task.Length > 12 ? task[..12] : task);
            seed = seed.Trim();
            if (string.IsNullOrWhiteSpace(seed))
                seed = sessionId;
            resolvedTitle = "sub: " + seed;
        }
        else
        {
            resolvedTitle = string.IsNullOrWhiteSpace(title) ? "新建会话" : title.Trim();
        }

        var meta = new SessionMetadata
        {
            Id = sessionId,
            WorkspaceId = workspaceId,
            SessionHash = sessionHash,
            Title = resolvedTitle,
            ProviderId = providerId,
            ModelId = modelId,
            MessageCount = 0,
            TotalInputTokens = 0,
            TotalOutputTokens = 0,
            TotalCachedTokens = 0,
            IsPinned = false,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            ParentSessionId = isSub ? parentSessionId : null,
            AgentRole = role,
            SubLabel = isSub ? (string.IsNullOrWhiteSpace(label) ? null : label) : null,
            SubStatus = isSub ? "pending" : null,
            CreatedByCallId = isSub ? createdByCallId : null,
            TaskPrompt = isSub ? (string.IsNullOrEmpty(taskIdx) ? null : taskIdx) : null,
            StorageFormatVersion = WorkspaceHistorySchema.CurrentFormatVersion,
            SessionKind = isSub ? "sub" : "main",
        };
        if (isSub)
            meta.TitleLocked = true;

        // 1. 保存 meta.json（元数据文件为权威源，先落盘再同步注册表）
        await _sessionRepository.SaveSessionMetaAsync(workspaceId, meta, ct).ConfigureAwait(false);

        // 2. 更新 sessions-index.json（读-改-写在同一把工作区锁内完成）
        await _sessionRepository
            .MutateSessionsIndexAsync(workspaceId, sessions => sessions.Insert(0, meta), ct)
            .ConfigureAwait(false);

        // 3. 同步工作区库 sessions 注册表（派生缓存，不符以 meta.json 覆盖）
        try
        {
            var registry = new SessionHistoryStore(
                new SessionHistoryDb(_sessionRepository.Storage)
            );
            await registry
                .RegisterSessionAsync(
                    workspaceId,
                    sessionId,
                    WorkspaceHistorySchema.CurrentFormatVersion,
                    meta.SessionKind,
                    ct
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                HaloAgent.Infrastructure.Logging.HaloLogger.App.Warn(
                    "[Workspace] registry sync failed sess=" + sessionId + ": " + ex.Message
                );
            }
            catch { }
        }

        try
        {
            HaloAgent.Infrastructure.Logging.HaloLogger.App.Info(
                $"[Session] created role={role} id={sessionId} parent={parentSessionId} label={label} call={createdByCallId}"
            );
        }
        catch { }
        return meta;
    }

    /// <summary>工作区库注册表启动对账：逐目录读元数据文件补齐派生缓存，老会话不进表，三业务表只读不写；仅统计真实修复数。</summary>
    public async Task<int> ReconcileWorkspaceRegistryAsync(
        string workspaceId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return 0;
        }
        int fixedCount = 0;
        try
        {
            string wsDir = Path.Combine(
                _sessionRepository.Storage.SessionsDirectory,
                workspaceId.Trim()
            );
            if (!Directory.Exists(wsDir))
            {
                return 0;
            }
            var db = new SessionHistoryDb(_sessionRepository.Storage);
            try
            {
                db.EnsureWorkspaceDatabase(workspaceId);
            }
            catch { }
            var registry = new SessionHistoryStore(db);
            string[] sessionDirs;
            try
            {
                sessionDirs = Directory.GetDirectories(wsDir);
            }
            catch
            {
                return 0;
            }
            foreach (string dir in sessionDirs)
            {
                ct.ThrowIfCancellationRequested();
                string sessionId = Path.GetFileName(
                    dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                );
                if (string.IsNullOrWhiteSpace(sessionId))
                {
                    continue;
                }
                SessionMetadata? meta;
                try
                {
                    meta = await _sessionRepository
                        .LoadSessionMetaAsync(workspaceId, sessionId, ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    continue;
                }
                if (meta == null || string.IsNullOrWhiteSpace(meta.Id))
                {
                    continue;
                }
                if (meta.StorageFormatVersion != WorkspaceHistorySchema.CurrentFormatVersion)
                {
                    continue;
                }
                string kind = string.Equals(
                    meta.SessionKind,
                    "sub",
                    StringComparison.OrdinalIgnoreCase
                )
                    ? "sub"
                    : string.Equals(
                        meta.SessionKind,
                        "archived",
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? "archived"
                        : "main";
                bool needsFix = true;
                try
                {
                    using var conn = db.OpenWorkspace(workspaceId);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "SELECT storage_format, session_kind FROM sessions WHERE session_id = $sid;";
                    cmd.Parameters.AddWithValue("$sid", meta.Id);
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        int fmt = reader.IsDBNull(0) ? -1 : reader.GetInt32(0);
                        string regKind = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        if (
                            fmt == WorkspaceHistorySchema.CurrentFormatVersion
                            && string.Equals(regKind, kind, StringComparison.Ordinal)
                        )
                        {
                            needsFix = false;
                        }
                    }
                }
                catch
                {
                    needsFix = true;
                }
                if (!needsFix)
                {
                    continue;
                }
                try
                {
                    await registry
                        .RegisterSessionAsync(
                            workspaceId,
                            meta.Id,
                            WorkspaceHistorySchema.CurrentFormatVersion,
                            kind,
                            ct
                        )
                        .ConfigureAwait(false);
                    fixedCount++;
                }
                catch (Exception ex)
                {
                    try
                    {
                        HaloLogger.App.Warn(
                            "[Workspace] reconcile failed sess=" + meta.Id + ": " + ex.Message
                        );
                    }
                    catch { }
                }
            }
        }
        catch { }
        return fixedCount;
    }

    /// <summary>
    /// 查主下全部子：按创建时间倒序（最新在最上面），同刻以 Id 降序保稳定；坏时间（零值/年份早于 2000 的老数据）垫底。
    /// </summary>
    public async Task<List<SessionMetadata>> GetSubSessionsAsync(
        string workspaceId,
        string parentSessionId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(parentSessionId))
            return new List<SessionMetadata>();
        var sessions = await _sessionRepository
            .LoadSessionsIndexAsync(workspaceId, ct)
            .ConfigureAwait(false);
        return sessions
            .Where(s =>
                string.Equals(
                    s.ParentSessionId,
                    parentSessionId,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .OrderBy(s => IsBadCreatedAt(s.CreatedAtUtc))
            .ThenByDescending(s => s.CreatedAtUtc)
            .ThenByDescending(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsBadCreatedAt(DateTime createdAtUtc) =>
        createdAtUtc == default || createdAtUtc.Year < 2000;

    public async Task<SessionMetadata?> GetSubSessionAsync(
        string workspaceId,
        string parentSessionId,
        string subSessionId,
        CancellationToken ct = default
    )
    {
        var meta = await _sessionRepository
            .LoadSessionMetaAsync(workspaceId, subSessionId, ct)
            .ConfigureAwait(false);
        if (meta == null)
            return null;
        if (
            !string.Equals(
                meta.ParentSessionId,
                parentSessionId,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return null;
        return meta;
    }

    public async Task<bool> UpdateSubStatusAsync(
        string workspaceId,
        string sessionId,
        string status,
        CancellationToken ct = default
    )
    {
        using var workspaceLease =
            TryAcquireWorkspaceSharedLease(workspaceId)
            ?? throw new InvalidOperationException("WORKSPACE_BUSY");
        var meta = await _sessionRepository
            .LoadSessionMetaAsync(workspaceId, sessionId, ct)
            .ConfigureAwait(false);
        if (meta == null)
            return false;

        meta.SubStatus = status;
        meta.UpdatedAtUtc = DateTime.UtcNow;
        await _sessionRepository.SaveSessionMetaAsync(workspaceId, meta, ct).ConfigureAwait(false);

        // index 的 SubStatus/UpdatedAtUtc 与 meta 同步；读-改-写在同一把工作区锁内完成。
        await _sessionRepository
            .MutateSessionsIndexAsync(
                workspaceId,
                sessions =>
                {
                    int idx = sessions.FindIndex(s =>
                        string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (idx >= 0)
                    {
                        sessions[idx].SubStatus = status;
                        sessions[idx].UpdatedAtUtc = meta.UpdatedAtUtc;
                    }
                },
                ct
            )
            .ConfigureAwait(false);
        return true;
    }

    public Task<SessionMetadata?> GetSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        return _sessionRepository.LoadSessionMetaAsync(workspaceId, sessionId, ct);
    }

    public Task<List<UnifiedChatMessage>> GetSessionMessagesAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        return _sessionRepository.GetMessagesAsync(workspaceId, sessionId, ct);
    }
}
