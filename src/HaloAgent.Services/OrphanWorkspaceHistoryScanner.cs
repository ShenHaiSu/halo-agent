using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;

namespace HaloAgent.Services;

/// <summary>
/// 只读扫描未登记的工作区历史库目录：一层目录枚举 + 工作区索引差集，不做递归求和或数据库探测。
/// </summary>
public sealed class OrphanWorkspaceHistoryScanner
{
    private const string WorkspacesIndexFileName = "workspaces-index.json";
    private const string HistoryDbFileName = "history.db";
    private const string SessionsIndexFileName = "sessions-index.json";
    private const string SessionDirectoryPrefix = "sess_";
    private const string IndexUnavailableReason = "WORKSPACES_INDEX_UNAVAILABLE";
    private const string SessionsDirUnavailableReason = "SESSIONS_DIR_UNAVAILABLE";

    private static readonly Regex WorkspaceIdPattern =
        new(@"^ws_[0-9a-f]{10}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IStoragePathProvider _storage;
    private readonly ISessionRepository _sessionRepository;
    private readonly OrphanWorkspaceHistoryService? _stateService;
    private readonly Func<DateTime> _nowUtc;

    public OrphanWorkspaceHistoryScanner(
        IStoragePathProvider storage,
        ISessionRepository sessionRepository,
        OrphanWorkspaceHistoryService? stateService = null,
        Func<DateTime>? nowUtc = null
    )
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _sessionRepository =
            sessionRepository ?? throw new ArgumentNullException(nameof(sessionRepository));
        _stateService = stateService;
        _nowUtc = nowUtc ?? (() => DateTime.UtcNow);
    }

    public async Task<OrphanWorkspaceHistoryScanResult> ScanAsync(CancellationToken ct = default)
    {
        string scannedAtUtc = _nowUtc().ToString("o");
        HaloLogger.App.Info("[OrphanWorkspaceHistory] scan started");

        var (registeredIds, skippedReason) = await LoadRegisteredIdsAsync(ct).ConfigureAwait(false);
        if (registeredIds is null)
        {
            HaloLogger.App.Warn(
                $"[OrphanWorkspaceHistory] scan skipped: {skippedReason ?? IndexUnavailableReason}"
            );
            return new OrphanWorkspaceHistoryScanResult
            {
                ScannedAtUtc = scannedAtUtc,
                SkippedReason = skippedReason ?? IndexUnavailableReason
            };
        }

        string sessionsRoot = _storage.SessionsDirectory;
        if (!Directory.Exists(sessionsRoot))
        {
            HaloLogger.App.Info(
                "[OrphanWorkspaceHistory] scan finished: sessions directory absent"
            );
            return new OrphanWorkspaceHistoryScanResult { ScannedAtUtc = scannedAtUtc };
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(sessionsRoot);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            HaloLogger.App.Warn("[OrphanWorkspaceHistory] sessions directory unavailable", ex);
            return new OrphanWorkspaceHistoryScanResult
            {
                ScannedAtUtc = scannedAtUtc,
                SkippedReason = SessionsDirUnavailableReason
            };
        }

        var state =
            _stateService == null
                ? null
                : await _stateService.LoadStateAsync(ct).ConfigureAwait(false);
        DateTime nowUtc = _nowUtc();
        var items = new List<OrphanWorkspaceHistoryItem>();
        var snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeEntry>(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (string directory in directories)
        {
            ct.ThrowIfCancellationRequested();
            string workspaceId = Path.GetFileName(directory);
            if (!WorkspaceIdPattern.IsMatch(workspaceId))
                continue;

            int failureCount = 0;
            if (
                state != null
                && state.FailureCounts.TryGetValue(workspaceId.ToLowerInvariant(), out int count)
            )
                failureCount = count;

            var item = TryBuildItem(directory, registeredIds, failureCount);
            if (item == null)
                continue;

            items.Add(item);
            string key = workspaceId.ToLowerInvariant();
            if (
                state != null
                && state.Snoozes.TryGetValue(key, out var snooze)
                && DateTime.TryParse(
                    snooze.SnoozedUntilUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTime untilUtc
                )
                && untilUtc > nowUtc
            )
                snoozes[key] = new OrphanWorkspaceHistorySnoozeEntry
                {
                    SnoozedUntilUtc = snooze.SnoozedUntilUtc,
                    Days = snooze.Days
                };
        }

        items.Sort(
            (left, right) =>
                StringComparer.OrdinalIgnoreCase.Compare(left.WorkspaceId, right.WorkspaceId)
        );
        HaloLogger.App.Info($"[OrphanWorkspaceHistory] scan finished: {items.Count} orphan(s)");

        return new OrphanWorkspaceHistoryScanResult
        {
            Items = items,
            Snoozes = snoozes,
            ScannedAtUtc = scannedAtUtc
        };
    }

    private async Task<(HashSet<string>? Ids, string? SkippedReason)> LoadRegisteredIdsAsync(
        CancellationToken ct
    )
    {
        string indexPath = Path.Combine(
            _sessionRepository.Storage.WorkspacesDirectory,
            WorkspacesIndexFileName
        );
        try
        {
            if (!File.Exists(indexPath))
            {
                HaloLogger.App.Warn("[OrphanWorkspaceHistory] workspaces index missing");
                return (null, IndexUnavailableReason);
            }

            string raw = await File.ReadAllTextAsync(indexPath, Encoding.UTF8, ct)
                .ConfigureAwait(false);
            var workspaces =
                JsonSerializer.Deserialize<List<WorkspaceInfo>>(
                    raw,
                    HaloJsonOptions.IndentedCamelCase
                ) ?? throw new JsonException("Workspaces index deserialized to null.");

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var workspace in workspaces)
            {
                if (!string.IsNullOrWhiteSpace(workspace?.Id))
                    ids.Add(workspace.Id);
            }
            return (ids, null);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            HaloLogger.App.Warn("[OrphanWorkspaceHistory] workspaces index unavailable", ex);
            return (null, IndexUnavailableReason);
        }
    }

    private OrphanWorkspaceHistoryItem? TryBuildItem(
        string directory,
        HashSet<string> registeredIds,
        int failureCount
    )
    {
        string workspaceId = Path.GetFileName(directory);
        if (registeredIds.Contains(workspaceId))
            return null;

        if (
            !SessionDirectoryDeletion.TryResolveWorkspaceDirectory(
                _storage,
                workspaceId,
                out string resolved
            )
        )
        {
            HaloLogger.App.Warn(
                $"[OrphanWorkspaceHistory] unsafe directory skipped: {workspaceId}"
            );
            return null;
        }

        bool isReparsePoint;
        try
        {
            isReparsePoint = SafeDirectoryDelete.ContainsReparsePoint(resolved, ct: default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HaloLogger.App.Warn(
                $"[OrphanWorkspaceHistory] cannot inspect directory attributes: {workspaceId}",
                ex
            );
            return null;
        }
        if (isReparsePoint)
        {
            HaloLogger.App.Warn($"[OrphanWorkspaceHistory] reparse point skipped: {workspaceId}");
            return null;
        }

        if (!HasHistorySignature(resolved, workspaceId))
            return null;

        return new OrphanWorkspaceHistoryItem
        {
            WorkspaceId = workspaceId,
            DatabasePath = _storage.GetWorkspaceDbPath(workspaceId),
            SizeBytes = EstimateSizeBytes(workspaceId),
            DetectedAtUtc = _nowUtc().ToString("o"),
            ConsecutiveFailureCount = failureCount,
            ForceAlert = failureCount >= OrphanWorkspaceHistoryService.ForceAlertThreshold
        };
    }

    private static bool HasHistorySignature(string directory, string workspaceId)
    {
        if (
            File.Exists(Path.Combine(directory, HistoryDbFileName))
            || File.Exists(Path.Combine(directory, SessionsIndexFileName))
        )
            return true;

        try
        {
            return Directory
                .EnumerateDirectories(directory)
                .Any(path =>
                    Path.GetFileName(path)
                        .StartsWith(SessionDirectoryPrefix, StringComparison.Ordinal)
                );
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HaloLogger.App.Warn(
                $"[OrphanWorkspaceHistory] cannot enumerate directory: {workspaceId}",
                ex
            );
            return false;
        }
    }

    private long EstimateSizeBytes(string workspaceId)
    {
        string dbPath = _storage.GetWorkspaceDbPath(workspaceId);
        string[] candidates =
        {
            dbPath,
            _storage.GetWorkspaceBackupPath(workspaceId),
            dbPath + "-wal",
            dbPath + "-shm"
        };
        long total = 0;
        foreach (string path in candidates)
        {
            try
            {
                total += new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HaloLogger.App.Warn(
                    $"[OrphanWorkspaceHistory] cannot stat file: {Path.GetFileName(path)}",
                    ex
                );
            }
        }
        return total;
    }
}
