using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;

namespace HaloAgent.Services;

/// <summary>静默状态文件内容：键为小写工作区 ID，随数据根迁移与备份恢复。</summary>
public sealed class OrphanWorkspaceHistoryState
{
    public int SchemaVersion { get; init; } = 1;
    public Dictionary<string, OrphanWorkspaceHistorySnoozeState> Snoozes { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> FailureCounts { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public sealed class OrphanWorkspaceHistorySnoozeState
{
    public string SnoozedUntilUtc { get; init; } = string.Empty;
    public string SnoozedAtUtc { get; init; } = string.Empty;
    public int Days { get; init; }
}

/// <summary>
/// 未登记历史库的删除安全门、按工作区静默持久化与防掩盖闸门。
/// 只操作数据根 sessions/&lt;id&gt; 与 config 状态文件，绝不写索引、绝不触碰项目盘。
/// </summary>
public sealed class OrphanWorkspaceHistoryService
{
    public const int ForceAlertThreshold = 3;

    private const string StateFileName = "workspace-orphan-history-state.json";
    private const string WorkspacesIndexFileName = "workspaces-index.json";
    private const string SessionDirectoryPrefix = "sess_";
    private const int StateSchemaVersion = 1;
    private const int MaxStateEntries = 500;
    private static readonly TimeSpan WorkspaceExclusiveTimeout = TimeSpan.FromSeconds(5);

    private static readonly Regex WorkspaceIdPattern =
        new(@"^ws_[0-9a-f]{10}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IStoragePathProvider _storage;
    private readonly ISessionRepository _sessionRepository;
    private readonly Action<string>? _cancelSessionTree;
    private readonly WorkspaceLifecycleGate _lifecycleGate;
    private readonly Func<DateTime> _nowUtc;
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    public OrphanWorkspaceHistoryService(
        IStoragePathProvider storage,
        ISessionRepository sessionRepository,
        Action<string>? cancelSessionTree = null,
        WorkspaceLifecycleGate? lifecycleGate = null,
        Func<DateTime>? nowUtc = null
    )
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _sessionRepository =
            sessionRepository ?? throw new ArgumentNullException(nameof(sessionRepository));
        _cancelSessionTree = cancelSessionTree;
        _lifecycleGate = lifecycleGate ?? WorkspaceLifecycleGate.Shared;
        _nowUtc = nowUtc ?? (() => DateTime.UtcNow);
    }

    public static bool IsValidWorkspaceId(string? workspaceId) =>
        !string.IsNullOrWhiteSpace(workspaceId) && WorkspaceIdPattern.IsMatch(workspaceId.Trim());

    private string StateFilePath => Path.Combine(_storage.ConfigDirectory, StateFileName);

    /// <summary>只读加载静默与失败计数；状态损坏回空对象并记日志，不写文件、不阻断扫描。</summary>
    public async Task<OrphanWorkspaceHistoryState> LoadStateAsync(CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadStateNoLockAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<OrphanWorkspaceHistorySnoozeResult> SnoozeAsync(
        string workspaceId,
        int days,
        CancellationToken ct = default
    )
    {
        string wsId = workspaceId?.Trim() ?? string.Empty;
        if (!IsValidWorkspaceId(wsId))
            throw new ArgumentException("Invalid workspace ID.", nameof(workspaceId));
        if (days is not (0 or 1 or 7 or 30))
            throw new ArgumentOutOfRangeException(
                nameof(days),
                "Snooze days must be 0, 1, 7 or 30."
            );

        DateTime nowUtc = _nowUtc();
        string snoozedUntilUtc = string.Empty;
        await MutateStateAsync(
                state =>
                {
                    string key = wsId.ToLowerInvariant();
                    if (days == 0)
                    {
                        state.Snoozes.Remove(key);
                        return;
                    }

                    DateTime newUntilUtc = nowUtc.AddDays(days);
                    if (
                        state.Snoozes.TryGetValue(key, out var existing)
                        && TryParseUtc(existing.SnoozedAtUtc, out DateTime existingAtUtc)
                        && existingAtUtc <= nowUtc.AddDays(1)
                        && TryParseUtc(existing.SnoozedUntilUtc, out DateTime existingUntilUtc)
                        && existingUntilUtc > newUntilUtc
                    )
                        newUntilUtc = existingUntilUtc;

                    snoozedUntilUtc = newUntilUtc.ToString("o", CultureInfo.InvariantCulture);
                    state.Snoozes[key] = new OrphanWorkspaceHistorySnoozeState
                    {
                        SnoozedUntilUtc = snoozedUntilUtc,
                        SnoozedAtUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                        Days = days
                    };
                },
                ct
            )
            .ConfigureAwait(false);

        return new OrphanWorkspaceHistorySnoozeResult
        {
            WorkspaceId = wsId,
            Days = days,
            SnoozedUntilUtc = snoozedUntilUtc
        };
    }

    public async Task<OrphanWorkspaceHistoryDeleteResult> DeleteAsync(
        string workspaceId,
        CancellationToken ct = default
    )
    {
        string wsId = workspaceId?.Trim() ?? string.Empty;
        try
        {
            if (!IsValidWorkspaceId(wsId))
                return Failure("INVALID_WORKSPACE_ID", "工作区 ID 不合法");

            string indexPath = Path.Combine(
                _sessionRepository.Storage.WorkspacesDirectory,
                WorkspacesIndexFileName
            );
            List<WorkspaceInfo> workspaces;
            try
            {
                if (!File.Exists(indexPath))
                    throw new IOException("Workspaces index is missing.");
                string raw = await File.ReadAllTextAsync(indexPath, Encoding.UTF8, ct)
                    .ConfigureAwait(false);
                workspaces =
                    JsonSerializer.Deserialize<List<WorkspaceInfo>>(
                        raw,
                        HaloJsonOptions.IndentedCamelCase
                    ) ?? throw new JsonException("Workspaces index deserialized to null.");
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                HaloLogger.App.Error(
                    $"[OrphanWorkspaceHistory] delete aborted: index unavailable workspaceId={wsId}",
                    ex
                );
                return await RecordFailureAsync(
                        wsId,
                        "WORKSPACES_INDEX_UNAVAILABLE",
                        "工作区索引不可读，拒绝删除",
                        null,
                        ct
                    )
                    .ConfigureAwait(false);
            }

            if (workspaces.Any(w => string.Equals(w.Id, wsId, StringComparison.OrdinalIgnoreCase)))
                return Failure("WORKSPACE_REGISTERED", "工作区已在索引中登记，拒绝删除");

            IDisposable? lease;
            try
            {
                lease = await _lifecycleGate
                    .TryAcquireExclusiveAsync(wsId, WorkspaceExclusiveTimeout, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            if (lease == null)
                return await RecordFailureAsync(
                        wsId,
                        "WORKSPACE_BUSY",
                        "工作区正在执行其他操作，请稍后重试",
                        null,
                        ct
                    )
                    .ConfigureAwait(false);

            using (lease)
            {
                if (
                    !SessionDirectoryDeletion.TryResolveWorkspaceDirectory(
                        _storage,
                        wsId,
                        out string sessionRoot
                    )
                )
                    return await RecordFailureAsync(
                            wsId,
                            "INVALID_WORKSPACE_ID",
                            "工作区路径越界，拒绝删除",
                            null,
                            ct
                        )
                        .ConfigureAwait(false);

                string expectedRoot = Path.GetFullPath(
                    Path.Combine(_storage.SessionsDirectory, wsId)
                );
                if (!string.Equals(sessionRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))
                    return await RecordFailureAsync(
                            wsId,
                            "INVALID_WORKSPACE_ID",
                            "工作区路径越界，拒绝删除",
                            null,
                            ct
                        )
                        .ConfigureAwait(false);

                if (SafeDirectoryDelete.ContainsReparsePoint(sessionRoot, ct))
                    return await RecordFailureAsync(
                            wsId,
                            "REPARSE_POINT_UNSUPPORTED",
                            "目录含重解析点，拒绝删除",
                            null,
                            ct
                        )
                        .ConfigureAwait(false);

                if (!TryCancelInFlightSessions(sessionRoot, wsId, out string? cancelError))
                    return await RecordFailureAsync(
                            wsId,
                            "CANCEL_FAILED",
                            cancelError ?? "在途会话取消失败",
                            null,
                            ct
                        )
                        .ConfigureAwait(false);

                if (!Directory.Exists(sessionRoot))
                {
                    await ClearStateAsync(wsId, ct).ConfigureAwait(false);
                    return new OrphanWorkspaceHistoryDeleteResult
                    {
                        Deleted = false,
                        AlreadyAbsent = true,
                        WorkspaceId = wsId
                    };
                }

                long freedBytes = EstimateFreedBytes(sessionRoot);
                string parent = Path.GetDirectoryName(sessionRoot) ?? string.Empty;
                bool deleted = SafeDirectoryDelete.TryDeleteChild(
                    parent,
                    Path.GetFileName(sessionRoot),
                    recursive: true,
                    ct,
                    out var failedPaths
                );
                if (!deleted)
                {
                    HaloLogger.App.Error(
                        $"[OrphanWorkspaceHistory] delete failed workspaceId={wsId} paths={string.Join(",", failedPaths)}"
                    );
                    return await RecordFailureAsync(
                            wsId,
                            "SESSION_DELETE_FAILED",
                            "历史库目录删除失败，文件可能被占用",
                            failedPaths,
                            ct
                        )
                        .ConfigureAwait(false);
                }

                await ClearStateAsync(wsId, ct).ConfigureAwait(false);
                HaloLogger.App.Info(
                    $"[OrphanWorkspaceHistory] deleted workspaceId={wsId} freedBytes={freedBytes}"
                );
                return new OrphanWorkspaceHistoryDeleteResult
                {
                    Deleted = true,
                    WorkspaceId = wsId
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error(
                $"[OrphanWorkspaceHistory] delete failed unexpectedly workspaceId={wsId}",
                ex
            );
            return await RecordFailureAsync(wsId, "ORPHAN_DELETE_FAILED", "孤儿历史库删除失败", null, ct)
                .ConfigureAwait(false);
        }
    }

    private bool TryCancelInFlightSessions(
        string sessionRoot,
        string workspaceId,
        out string? error
    )
    {
        error = null;
        if (!Directory.Exists(sessionRoot) || _cancelSessionTree == null)
            return true;

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(sessionRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HaloLogger.App.Warn(
                $"[OrphanWorkspaceHistory] cannot enumerate sessions workspaceId={workspaceId}",
                ex
            );
            error = "无法枚举在途会话目录";
            return false;
        }

        foreach (string directory in directories)
        {
            string name = Path.GetFileName(directory);
            if (!name.StartsWith(SessionDirectoryPrefix, StringComparison.Ordinal))
                continue;
            try
            {
                _cancelSessionTree(name);
            }
            catch (Exception ex)
            {
                HaloLogger.App.Error(
                    $"[OrphanWorkspaceHistory] cancel session failed workspaceId={workspaceId} sessionId={name}",
                    ex
                );
                error = "在途会话取消失败";
                return false;
            }
        }
        return true;
    }

    private static long EstimateFreedBytes(string directory)
    {
        long total = 0;
        try
        {
            foreach (
                string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            )
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    HaloLogger.App.Warn(
                        $"[OrphanWorkspaceHistory] cannot stat file: {Path.GetFileName(file)}",
                        ex
                    );
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HaloLogger.App.Warn("[OrphanWorkspaceHistory] cannot estimate deleted size", ex);
        }
        return total;
    }

    private async Task<OrphanWorkspaceHistoryDeleteResult> RecordFailureAsync(
        string wsId,
        string errorCode,
        string message,
        IReadOnlyList<string>? failedPaths,
        CancellationToken ct
    )
    {
        int count = 0;
        await MutateStateAsync(
                state =>
                {
                    string key = wsId.ToLowerInvariant();
                    count = state.FailureCounts.TryGetValue(key, out int existing)
                        ? existing + 1
                        : 1;
                    state.FailureCounts[key] = count;
                },
                ct
            )
            .ConfigureAwait(false);

        return new OrphanWorkspaceHistoryDeleteResult
        {
            WorkspaceId = wsId,
            ErrorCode = errorCode,
            Message = message,
            FailedPaths = failedPaths ?? Array.Empty<string>(),
            ConsecutiveFailureCount = count,
            ForceAlert = count >= ForceAlertThreshold
        };
    }

    private async Task ClearStateAsync(string wsId, CancellationToken ct)
    {
        await MutateStateAsync(
                state =>
                {
                    string key = wsId.ToLowerInvariant();
                    state.Snoozes.Remove(key);
                    state.FailureCounts.Remove(key);
                },
                ct
            )
            .ConfigureAwait(false);
    }

    private async Task<bool> MutateStateAsync(
        Action<OrphanWorkspaceHistoryState> mutate,
        CancellationToken ct
    )
    {
        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await ReadStateNoLockAsync(ct).ConfigureAwait(false);
            mutate(state);
            GarbageCollect(state, _nowUtc());
            try
            {
                await AtomicFileWriter
                    .WriteJsonAtomicAsync(StateFilePath, state, ct)
                    .ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HaloLogger.App.Warn("[OrphanWorkspaceHistory] state persistence failed", ex);
                return false;
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private async Task<OrphanWorkspaceHistoryState> ReadStateNoLockAsync(CancellationToken ct)
    {
        string path = StateFilePath;
        if (!File.Exists(path))
        {
            HaloLogger.App.Warn("[OrphanWorkspaceHistory] state file missing, using empty state");
            return NewState();
        }

        try
        {
            string raw = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<OrphanWorkspaceHistoryState>(
                raw,
                HaloJsonOptions.IndentedCamelCase
            );
            if (state == null || state.SchemaVersion != StateSchemaVersion)
            {
                HaloLogger.App.Warn(
                    $"[OrphanWorkspaceHistory] state schema unsupported: {state?.SchemaVersion}"
                );
                return NewState();
            }
            return NormalizeState(state);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            HaloLogger.App.Warn(
                "[OrphanWorkspaceHistory] state file unreadable, using empty state",
                ex
            );
            return NewState();
        }
    }

    private static OrphanWorkspaceHistoryState NewState() =>
        new()
        {
            SchemaVersion = StateSchemaVersion,
            Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>(
                StringComparer.OrdinalIgnoreCase
            ),
            FailureCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        };

    private static OrphanWorkspaceHistoryState NormalizeState(OrphanWorkspaceHistoryState source)
    {
        var snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>(
            StringComparer.OrdinalIgnoreCase
        );
        if (source.Snoozes != null)
            foreach (var entry in source.Snoozes)
                if (entry.Key != null && entry.Value != null)
                    snoozes[entry.Key.ToLowerInvariant()] = entry.Value;

        var failureCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (source.FailureCounts != null)
            foreach (var entry in source.FailureCounts)
                if (entry.Key != null)
                    failureCounts[entry.Key.ToLowerInvariant()] = entry.Value;

        return new OrphanWorkspaceHistoryState
        {
            SchemaVersion = StateSchemaVersion,
            Snoozes = snoozes,
            FailureCounts = failureCounts
        };
    }

    private void GarbageCollect(OrphanWorkspaceHistoryState state, DateTime nowUtc)
    {
        foreach (string key in state.Snoozes.Keys.ToList())
        {
            if (
                !WorkspaceIdPattern.IsMatch(key)
                || !TryParseUtc(state.Snoozes[key].SnoozedUntilUtc, out DateTime untilUtc)
                || untilUtc <= nowUtc
            )
                state.Snoozes.Remove(key);
        }

        foreach (string key in state.FailureCounts.Keys.ToList())
        {
            if (
                !WorkspaceIdPattern.IsMatch(key)
                || state.FailureCounts[key] <= 0
                || !Directory.Exists(Path.Combine(_storage.SessionsDirectory, key))
            )
                state.FailureCounts.Remove(key);
        }

        if (state.Snoozes.Count > MaxStateEntries)
        {
            foreach (
                string key in state
                    .Snoozes.OrderBy(entry => entry.Value.SnoozedUntilUtc, StringComparer.Ordinal)
                    .Take(state.Snoozes.Count - MaxStateEntries)
                    .Select(entry => entry.Key)
                    .ToList()
            )
                state.Snoozes.Remove(key);
        }

        if (state.FailureCounts.Count > MaxStateEntries)
        {
            foreach (
                string key in state
                    .FailureCounts.OrderBy(entry => entry.Value)
                    .Take(state.FailureCounts.Count - MaxStateEntries)
                    .Select(entry => entry.Key)
                    .ToList()
            )
                state.FailureCounts.Remove(key);
        }
    }

    private static bool TryParseUtc(string? value, out DateTime utc)
    {
        if (
            !string.IsNullOrWhiteSpace(value)
            && DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out utc
            )
        )
        {
            utc = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc;
            return true;
        }
        utc = default;
        return false;
    }

    private static OrphanWorkspaceHistoryDeleteResult Failure(string errorCode, string message) =>
        new() { ErrorCode = errorCode, Message = message };
}
