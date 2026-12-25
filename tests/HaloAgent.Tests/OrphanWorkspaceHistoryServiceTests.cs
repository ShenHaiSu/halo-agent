using System.Diagnostics;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Host.Desktop.Bridge;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>孤儿历史库删除安全门、静默持久化与防掩盖闸门验收。</summary>
[Collection("Serial-HaloLogger")]
public sealed class OrphanWorkspaceHistoryServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly SessionRepository _repository;
    private readonly OrphanWorkspaceHistoryService _service;
    private readonly OrphanWorkspaceHistoryScanner _scanner;

    public OrphanWorkspaceHistoryServiceTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloOrphanDelete_" + Guid.NewGuid().ToString("N")
        );
        _bootstrapRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloOrphanDeleteBoot_" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _repository = new SessionRepository(_storage);
        _service = new OrphanWorkspaceHistoryService(_storage, _repository);
        _scanner = new OrphanWorkspaceHistoryScanner(_storage, _repository, _service);
        WriteIndex(Array.Empty<WorkspaceInfo>());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, true);
        }
        catch { }
        try
        {
            Directory.Delete(_bootstrapRoot, true);
        }
        catch { }
    }

    private static string NewWorkspaceId() => "ws_" + Guid.NewGuid().ToString("N")[..10];

    private string IndexPath => Path.Combine(_storage.WorkspacesDirectory, "workspaces-index.json");

    private string StateFilePath =>
        Path.Combine(_storage.ConfigDirectory, "workspace-orphan-history-state.json");

    private void WriteIndex(IReadOnlyList<WorkspaceInfo> workspaces) =>
        File.WriteAllText(
            IndexPath,
            JsonSerializer.Serialize(workspaces, HaloJsonOptions.IndentedCamelCase)
        );

    private void WriteState(OrphanWorkspaceHistoryState state) =>
        AtomicFileWriter.WriteJsonAtomic(StateFilePath, state);

    private OrphanWorkspaceHistoryState? ReadState() =>
        File.Exists(StateFilePath)
            ? JsonSerializer.Deserialize<OrphanWorkspaceHistoryState>(
                File.ReadAllText(StateFilePath),
                HaloJsonOptions.IndentedCamelCase
            )
            : null;

    private string CreateOrphanDirectory(string workspaceId)
    {
        string path = Path.Combine(_storage.SessionsDirectory, workspaceId);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "history.db"), new byte[128]);
        return path;
    }

    [Fact]
    public async Task DeleteRemovesOrphanDirectoryWithoutTouchingIndexOrProjectHaloAgent()
    {
        string id = NewWorkspaceId();
        string dir = CreateOrphanDirectory(id);
        Directory.CreateDirectory(Path.Combine(dir, "sess_20261225_abcdef"));
        byte[] indexBefore = File.ReadAllBytes(IndexPath);

        string projectRoot = Path.Combine(_tempRoot, "project");
        string haloMarker = Path.Combine(projectRoot, ".haloagent", "marker.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(haloMarker)!);
        File.WriteAllText(haloMarker, "keep-me");

        var result = await _service.DeleteAsync(id);

        Assert.True(result.Deleted);
        Assert.False(result.AlreadyAbsent);
        Assert.Equal(id, result.WorkspaceId);
        Assert.Null(result.ErrorCode);
        Assert.Empty(result.FailedPaths);
        Assert.False(Directory.Exists(dir));
        Assert.Equal(indexBefore, File.ReadAllBytes(IndexPath));
        Assert.Equal("keep-me", File.ReadAllText(haloMarker));
    }

    [Fact]
    public async Task RepeatedDeleteIsIdempotentAndClearsSnoozeAndFailureCount()
    {
        string id = NewWorkspaceId();
        string dir = CreateOrphanDirectory(id);
        string key = id.ToLowerInvariant();
        WriteState(
            new OrphanWorkspaceHistoryState
            {
                Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>
                {
                    [key] = new OrphanWorkspaceHistorySnoozeState
                    {
                        SnoozedUntilUtc = DateTime.UtcNow.AddDays(7).ToString("o"),
                        SnoozedAtUtc = DateTime.UtcNow.ToString("o"),
                        Days = 7
                    }
                },
                FailureCounts = new Dictionary<string, int> { [key] = 2 }
            }
        );

        var first = await _service.DeleteAsync(id);
        Assert.True(first.Deleted);
        var stateAfterFirst = ReadState();
        Assert.False(stateAfterFirst!.Snoozes.ContainsKey(key));
        Assert.False(stateAfterFirst.FailureCounts.ContainsKey(key));

        var second = await _service.DeleteAsync(id);
        Assert.False(second.Deleted);
        Assert.True(second.AlreadyAbsent);
        Assert.Null(second.ErrorCode);
        Assert.False(Directory.Exists(dir));
        var stateAfterSecond = ReadState();
        Assert.False(stateAfterSecond!.Snoozes.ContainsKey(key));
        Assert.False(stateAfterSecond.FailureCounts.ContainsKey(key));
    }

    [Fact]
    public async Task RegisteredWorkspaceIsRejectedAndDirectoryRemains()
    {
        string id = NewWorkspaceId();
        string dir = CreateOrphanDirectory(id);
        WriteIndex(
            new[]
            {
                new WorkspaceInfo { Id = id, Name = "live" }
            }
        );
        byte[] indexBefore = File.ReadAllBytes(IndexPath);

        var result = await _service.DeleteAsync(id);

        Assert.Equal("WORKSPACE_REGISTERED", result.ErrorCode);
        Assert.False(result.Deleted);
        Assert.False(result.AlreadyAbsent);
        Assert.True(Directory.Exists(dir));
        Assert.Equal(indexBefore, File.ReadAllBytes(IndexPath));
    }

    [Theory]
    [InlineData("..\\outside")]
    [InlineData("ws_ABCDEF1234")]
    [InlineData("ws_0123456789.tmp")]
    [InlineData("ws_012345678")]
    public async Task InvalidWorkspaceIdRejectsWithoutDeleting(string candidate)
    {
        var result = await _service.DeleteAsync(candidate);

        Assert.Equal("INVALID_WORKSPACE_ID", result.ErrorCode);
        Assert.False(result.Deleted);
        Assert.False(File.Exists(StateFilePath));
    }

    [Fact]
    public async Task ReparsePointDirectoryIsRejectedWithoutDeletingTarget()
    {
        string target = Path.Combine(_tempRoot, "outside-target");
        Directory.CreateDirectory(target);
        string marker = Path.Combine(target, "history.db");
        File.WriteAllBytes(marker, new byte[64]);
        string linkId = NewWorkspaceId();
        string link = Path.Combine(_storage.SessionsDirectory, linkId);
        CreateJunction(link, target);
        try
        {
            var result = await _service.DeleteAsync(linkId);

            Assert.Equal("REPARSE_POINT_UNSUPPORTED", result.ErrorCode);
            Assert.False(result.Deleted);
            Assert.True(Directory.Exists(link));
            Assert.True(File.Exists(marker));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link, false);
        }
    }

    [Fact]
    public async Task ExclusiveGateBusyRejectsAndIncrementsFailureCount()
    {
        string id = NewWorkspaceId();
        CreateOrphanDirectory(id);
        using var sharedLease = WorkspaceLifecycleGate.Shared.TryAcquireShared(id);
        Assert.NotNull(sharedLease);

        var result = await _service.DeleteAsync(id);

        Assert.Equal("WORKSPACE_BUSY", result.ErrorCode);
        Assert.Equal(1, result.ConsecutiveFailureCount);
        Assert.False(result.ForceAlert);
        Assert.Equal(1, ReadState()!.FailureCounts[id.ToLowerInvariant()]);
    }

    [Fact]
    public async Task DeleteIoFailureReportsFailedPathsAndForcesAlertAfterThreeConsecutiveFailures()
    {
        string id = NewWorkspaceId();
        string dir = CreateOrphanDirectory(id);
        string lockedFile = Path.Combine(dir, "history.db");
        using var lockStream = new FileStream(
            lockedFile,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None
        );

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            var result = await _service.DeleteAsync(id);

            Assert.Equal("SESSION_DELETE_FAILED", result.ErrorCode);
            Assert.Contains(dir, result.FailedPaths);
            Assert.Equal(attempt, result.ConsecutiveFailureCount);
            Assert.Equal(attempt >= 3, result.ForceAlert);
            Assert.Equal(attempt, ReadState()!.FailureCounts[id.ToLowerInvariant()]);
        }

        var scan = await _scanner.ScanAsync();
        var item = Assert.Single(scan.Items);
        Assert.Equal(3, item.ConsecutiveFailureCount);
        Assert.True(item.ForceAlert);

        lockStream.Dispose();
        var recovered = await _service.DeleteAsync(id);
        Assert.True(recovered.Deleted);
        Assert.False(Directory.Exists(dir));
        Assert.False(ReadState()!.FailureCounts.ContainsKey(id.ToLowerInvariant()));
    }

    [Fact]
    public async Task BridgeDeleteFailureEnvelopeKeepsFailedPathsAndForceAlert()
    {
        var facade = new HostBridgeFacade(null, _storage);
        string id = NewWorkspaceId();
        string dir = CreateOrphanDirectory(id);
        string lockedFile = Path.Combine(dir, "history.db");
        using var lockStream = new FileStream(
            lockedFile,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None
        );

        var first = await facade.DeleteOrphanWorkspaceHistory(id);
        Assert.False(first.Ok);
        Assert.Equal("SESSION_DELETE_FAILED", first.Code);
        Assert.Contains(dir, first.Data!.FailedPaths);
        Assert.Equal(1, first.Data.ConsecutiveFailureCount);
        Assert.False(first.Data.ForceAlert);

        for (int attempt = 2; attempt <= 3; attempt++)
        {
            var next = await facade.DeleteOrphanWorkspaceHistory(id);
            Assert.False(next.Ok);
            Assert.Equal("SESSION_DELETE_FAILED", next.Code);
            Assert.Contains(dir, next.Data!.FailedPaths);
            Assert.Equal(attempt, next.Data.ConsecutiveFailureCount);
            Assert.Equal(attempt >= 3, next.Data.ForceAlert);
        }

        string json = JsonSerializer.Serialize(first, HaloJsonOptions.CompactCamelCase);
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("\"code\":\"SESSION_DELETE_FAILED\"", json);
        Assert.Contains("\"data\":{", json);
        Assert.Contains("\"failedPaths\":[", json);
        Assert.Contains("\"consecutiveFailureCount\":1", json);
        Assert.Contains("\"forceAlert\":false", json);
        Assert.DoesNotContain("\"FailedPaths\"", json);
    }

    [Fact]
    public async Task SnoozePresetsRepeatUsesMaxAndRejectsInvalidInputs()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        DateTime before = DateTime.UtcNow;

        var oneDay = await _service.SnoozeAsync(id, 1);
        Assert.Equal(id, oneDay.WorkspaceId);
        Assert.Equal(1, oneDay.Days);
        Assert.InRange(
            DateTime.Parse(oneDay.SnoozedUntilUtc).ToUniversalTime(),
            before.AddDays(1).AddSeconds(-2),
            DateTime.UtcNow.AddDays(1).AddSeconds(2)
        );

        var sevenDays = await _service.SnoozeAsync(id, 7);
        Assert.Equal(7, sevenDays.Days);
        Assert.InRange(
            DateTime.Parse(sevenDays.SnoozedUntilUtc).ToUniversalTime(),
            before.AddDays(7).AddSeconds(-2),
            DateTime.UtcNow.AddDays(7).AddSeconds(2)
        );

        var thirtyDays = await _service.SnoozeAsync(id, 30);
        Assert.Equal(30, thirtyDays.Days);

        var shorterRepeat = await _service.SnoozeAsync(id, 1);
        Assert.Equal(1, shorterRepeat.Days);
        Assert.Equal(thirtyDays.SnoozedUntilUtc, shorterRepeat.SnoozedUntilUtc);
        Assert.Equal(1, ReadState()!.Snoozes[key].Days);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.SnoozeAsync(id, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SnoozeAsync("../bad", 7));
    }

    [Fact]
    public async Task SnoozeZeroClearsEntryAndScanRestoresPrompt()
    {
        string id = NewWorkspaceId();
        CreateOrphanDirectory(id);
        string key = id.ToLowerInvariant();

        await _service.SnoozeAsync(id, 7);
        var snoozedScan = await _scanner.ScanAsync();
        Assert.Equal(7, Assert.Single(snoozedScan.Snoozes).Value.Days);
        Assert.True(snoozedScan.Snoozes.ContainsKey(key));

        var cleared = await _service.SnoozeAsync(id, 0);
        Assert.Equal(string.Empty, cleared.SnoozedUntilUtc);
        Assert.Equal(0, cleared.Days);
        Assert.False(ReadState()!.Snoozes.ContainsKey(key));

        var restoredScan = await _scanner.ScanAsync();
        Assert.Single(restoredScan.Items);
        Assert.Empty(restoredScan.Snoozes);
    }

    [Fact]
    public async Task ClockRollbackResetsSnoozeInsteadOfExtendingIt()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        DateTime now = DateTime.UtcNow;
        WriteState(
            new OrphanWorkspaceHistoryState
            {
                Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>
                {
                    [key] = new OrphanWorkspaceHistorySnoozeState
                    {
                        SnoozedAtUtc = now.AddDays(5).ToString("o"),
                        SnoozedUntilUtc = now.AddDays(30).ToString("o"),
                        Days = 30
                    }
                }
            }
        );

        var result = await _service.SnoozeAsync(id, 1);

        Assert.InRange(
            DateTime.Parse(result.SnoozedUntilUtc).ToUniversalTime(),
            now.AddDays(1).AddSeconds(-2),
            DateTime.UtcNow.AddDays(1).AddSeconds(2)
        );
        var entry = ReadState()!.Snoozes[key];
        Assert.Equal(1, entry.Days);
        Assert.True(DateTime.Parse(entry.SnoozedAtUtc).ToUniversalTime() <= DateTime.UtcNow);
    }

    [Fact]
    public async Task CorruptHighSchemaOrMissingStateReturnsEmptyAndLogsWarn()
    {
        HaloLogger.Initialize(_storage.LogsDirectory);
        string id = NewWorkspaceId();

        File.WriteAllText(StateFilePath, "{not-json");
        var corrupt = await _service.LoadStateAsync();
        Assert.Empty(corrupt.Snoozes);
        Assert.Empty(corrupt.FailureCounts);

        WriteState(
            new OrphanWorkspaceHistoryState
            {
                SchemaVersion = 99,
                Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>
                {
                    [id.ToLowerInvariant()] = new OrphanWorkspaceHistorySnoozeState
                    {
                        SnoozedUntilUtc = DateTime.UtcNow.AddDays(7).ToString("o"),
                        Days = 7
                    }
                }
            }
        );
        var highSchema = await _service.LoadStateAsync();
        Assert.Empty(highSchema.Snoozes);

        File.Delete(StateFilePath);
        var missing = await _service.LoadStateAsync();
        Assert.Empty(missing.Snoozes);
        Assert.Empty(missing.FailureCounts);

        await HaloLogger.FlushAsync(TimeSpan.FromSeconds(5));
        string logPath = Path.Combine(
            HaloLogger.CurrentLogsDirectory,
            $"app-{DateTime.Now:yyyyMMdd}.log"
        );
        Assert.True(File.Exists(logPath));
        string content = File.ReadAllText(logPath);
        Assert.Contains("WARN ", content);
        Assert.Contains("[OrphanWorkspaceHistory]", content);
    }

    [Fact]
    public async Task DeleteSuccessClearsSnoozeAndFailureCount()
    {
        string id = NewWorkspaceId();
        CreateOrphanDirectory(id);
        string key = id.ToLowerInvariant();
        WriteState(
            new OrphanWorkspaceHistoryState
            {
                Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>
                {
                    [key] = new OrphanWorkspaceHistorySnoozeState
                    {
                        SnoozedUntilUtc = DateTime.UtcNow.AddDays(30).ToString("o"),
                        SnoozedAtUtc = DateTime.UtcNow.ToString("o"),
                        Days = 30
                    }
                },
                FailureCounts = new Dictionary<string, int> { [key] = 2 }
            }
        );

        var result = await _service.DeleteAsync(id);
        Assert.True(result.Deleted);
        var state = ReadState();
        Assert.False(state!.Snoozes.ContainsKey(key));
        Assert.False(state.FailureCounts.ContainsKey(key));

        var scan = await _scanner.ScanAsync();
        Assert.Empty(scan.Items);
        Assert.Empty(scan.Snoozes);
    }

    [Fact]
    public async Task StateMutationCollectsExpiredSnoozesStaleCountsAndCapsEntries()
    {
        string id = NewWorkspaceId();
        CreateOrphanDirectory(id);
        string key = id.ToLowerInvariant();
        DateTime now = DateTime.UtcNow;
        var snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeState>();
        var failureCounts = new Dictionary<string, int>();
        for (int i = 0; i < 520; i++)
        {
            string filler = "ws_" + i.ToString("x10");
            snoozes[filler] = new OrphanWorkspaceHistorySnoozeState
            {
                SnoozedUntilUtc = now.AddHours(12).ToString("o"),
                SnoozedAtUtc = now.ToString("o"),
                Days = 1
            };
            failureCounts[filler] = 1;
            Directory.CreateDirectory(Path.Combine(_storage.SessionsDirectory, filler));
        }
        snoozes["ws_deadbeef00"] = new OrphanWorkspaceHistorySnoozeState
        {
            SnoozedUntilUtc = now.AddDays(-1).ToString("o"),
            SnoozedAtUtc = now.AddDays(-2).ToString("o"),
            Days = 1
        };
        failureCounts["ws_deadbeef01"] = 1;
        WriteState(
            new OrphanWorkspaceHistoryState { Snoozes = snoozes, FailureCounts = failureCounts }
        );

        await _service.SnoozeAsync(id, 1);

        var state = ReadState()!;
        Assert.True(state.Snoozes.Count <= 500);
        Assert.True(state.FailureCounts.Count <= 500);
        Assert.True(state.Snoozes.ContainsKey(key));
        Assert.False(state.Snoozes.ContainsKey("ws_deadbeef00"));
        Assert.False(state.FailureCounts.ContainsKey("ws_deadbeef01"));
    }

    [Fact]
    public async Task BridgeMethodsValidateInputsAndCompleteScanSnoozeDeleteFlow()
    {
        var facade = new HostBridgeFacade(null, _storage);
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();

        var badDays = await facade.SnoozeOrphanWorkspaceHistory(id, 2);
        Assert.False(badDays.Ok);
        Assert.Equal("INVALID_SNOOZE_DAYS", badDays.Code);

        var badSnoozeId = await facade.SnoozeOrphanWorkspaceHistory("../bad", 7);
        Assert.False(badSnoozeId.Ok);
        Assert.Equal("INVALID_WORKSPACE_ID", badSnoozeId.Code);

        var badDeleteId = await facade.DeleteOrphanWorkspaceHistory("../bad");
        Assert.False(badDeleteId.Ok);
        Assert.Equal("INVALID_WORKSPACE_ID", badDeleteId.Code);

        CreateOrphanDirectory(id);
        var initialScan = await facade.ScanOrphanWorkspaceHistory();
        Assert.True(initialScan.Ok);
        Assert.Equal(id, Assert.Single(initialScan.Data!.Items).WorkspaceId);

        var snooze = await facade.SnoozeOrphanWorkspaceHistory(id, 7);
        Assert.True(snooze.Ok);
        Assert.Equal(7, snooze.Data!.Days);
        var snoozedScan = await facade.ScanOrphanWorkspaceHistory();
        Assert.True(snoozedScan.Data!.Snoozes.ContainsKey(key));

        var delete = await facade.DeleteOrphanWorkspaceHistory(id);
        Assert.True(delete.Ok);
        Assert.True(delete.Data!.Deleted);
        var finalScan = await facade.ScanOrphanWorkspaceHistory();
        Assert.Empty(finalScan.Data!.Items);
        Assert.Empty(finalScan.Data.Snoozes);
    }

    private (
        OrphanWorkspaceHistoryService Service,
        OrphanWorkspaceHistoryScanner Scanner,
        Action<DateTime> SetNow
    ) CreateClockDrivenPair()
    {
        DateTime now = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        Func<DateTime> nowUtc = () => now;
        var service = new OrphanWorkspaceHistoryService(_storage, _repository, nowUtc: nowUtc);
        var scanner = new OrphanWorkspaceHistoryScanner(_storage, _repository, service, nowUtc);
        return (service, scanner, value => now = value);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(30)]
    public async Task InjectedClockRestoresSnoozeAtOrAfterExpiryBoundary(int days)
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        CreateOrphanDirectory(id);
        var (service, scanner, setNow) = CreateClockDrivenPair();
        DateTime start = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        setNow(start);

        var snooze = await service.SnoozeAsync(id, days);
        DateTime until = start.AddDays(days);
        Assert.Equal(until.ToString("o"), snooze.SnoozedUntilUtc);
        Assert.Equal(until.ToString("o"), ReadState()!.Snoozes[key].SnoozedUntilUtc);

        setNow(until.AddTicks(-1));
        var beforeExpiry = await scanner.ScanAsync();
        Assert.Single(beforeExpiry.Items);
        Assert.Equal(days, Assert.Single(beforeExpiry.Snoozes).Value.Days);
        Assert.True(beforeExpiry.Snoozes.ContainsKey(key));
        Assert.Equal(until.AddTicks(-1).ToString("o"), beforeExpiry.ScannedAtUtc);
        Assert.Equal(
            until.AddTicks(-1).ToString("o"),
            Assert.Single(beforeExpiry.Items).DetectedAtUtc
        );

        setNow(until);
        var atExpiry = await scanner.ScanAsync();
        Assert.Single(atExpiry.Items);
        Assert.Empty(atExpiry.Snoozes);
    }

    [Fact]
    public async Task InjectedClockRepeatSnoozeKeepsMaxUntilAndZeroClears()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        CreateOrphanDirectory(id);
        var (service, scanner, setNow) = CreateClockDrivenPair();
        DateTime start = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        setNow(start);

        var seven = await service.SnoozeAsync(id, 7);
        var shorter = await service.SnoozeAsync(id, 1);
        Assert.Equal(seven.SnoozedUntilUtc, shorter.SnoozedUntilUtc);
        Assert.Equal(1, ReadState()!.Snoozes[key].Days);

        var thirty = await service.SnoozeAsync(id, 30);
        Assert.Equal(start.AddDays(30).ToString("o"), thirty.SnoozedUntilUtc);
        var shorterAgain = await service.SnoozeAsync(id, 7);
        Assert.Equal(thirty.SnoozedUntilUtc, shorterAgain.SnoozedUntilUtc);
        Assert.Equal(7, ReadState()!.Snoozes[key].Days);

        setNow(start.AddDays(29));
        var stillActive = await scanner.ScanAsync();
        Assert.Equal(
            thirty.SnoozedUntilUtc,
            Assert.Single(stillActive.Snoozes).Value.SnoozedUntilUtc
        );

        setNow(start.AddDays(30));
        var restored = await scanner.ScanAsync();
        Assert.Single(restored.Items);
        Assert.Empty(restored.Snoozes);

        var cleared = await service.SnoozeAsync(id, 0);
        Assert.Equal(string.Empty, cleared.SnoozedUntilUtc);
        Assert.Equal(0, cleared.Days);
        Assert.False(ReadState()!.Snoozes.ContainsKey(key));
    }

    [Fact]
    public async Task InjectedClockRollbackClampsSnoozeInsteadOfExtendingIt()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        CreateOrphanDirectory(id);
        var (service, scanner, setNow) = CreateClockDrivenPair();
        DateTime start = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        setNow(start);

        var initial = await service.SnoozeAsync(id, 30);
        Assert.Equal(start.AddDays(30).ToString("o"), initial.SnoozedUntilUtc);

        DateTime rolledBack = start.AddDays(-5);
        setNow(rolledBack);
        var clamped = await service.SnoozeAsync(id, 1);
        Assert.Equal(rolledBack.AddDays(1).ToString("o"), clamped.SnoozedUntilUtc);
        var entry = ReadState()!.Snoozes[key];
        Assert.Equal(1, entry.Days);
        Assert.Equal(rolledBack.ToString("o"), entry.SnoozedAtUtc);

        setNow(rolledBack.AddDays(1));
        var atBoundary = await scanner.ScanAsync();
        Assert.Single(atBoundary.Items);
        Assert.Empty(atBoundary.Snoozes);

        await service.SnoozeAsync(id, 7);
        var refreshed = ReadState()!.Snoozes[key];
        Assert.Equal(rolledBack.AddDays(1).AddDays(7).ToString("o"), refreshed.SnoozedUntilUtc);
        Assert.Equal(7, refreshed.Days);
    }

    [Fact]
    public async Task DataRootMigrationCarriesSnoozeStateAndKeepsItEffective()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        CreateOrphanDirectory(id);
        var snooze = await _service.SnoozeAsync(id, 7);
        Assert.True(File.Exists(StateFilePath));
        string stateBefore = File.ReadAllText(StateFilePath);

        string migratedRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloOrphanMigrated_" + Guid.NewGuid().ToString("N")
        );
        try
        {
            var migration = await _storage.ChangeDataRootAsync(
                migratedRoot,
                migrateExistingData: true
            );
            Assert.True(migration.Success);
            Assert.True(migration.MigratedData);

            string migratedStatePath = Path.Combine(
                migratedRoot,
                "config",
                "workspace-orphan-history-state.json"
            );
            Assert.True(File.Exists(migratedStatePath));
            Assert.Equal(stateBefore, File.ReadAllText(migratedStatePath));

            var migratedRepository = new SessionRepository(_storage);
            var migratedService = new OrphanWorkspaceHistoryService(_storage, migratedRepository);
            var migratedScanner = new OrphanWorkspaceHistoryScanner(
                _storage,
                migratedRepository,
                migratedService
            );
            var scan = await migratedScanner.ScanAsync();

            Assert.Equal(id, Assert.Single(scan.Items).WorkspaceId);
            var active = Assert.Single(scan.Snoozes);
            Assert.Equal(key, active.Key);
            Assert.Equal(7, active.Value.Days);
            Assert.Equal(snooze.SnoozedUntilUtc, active.Value.SnoozedUntilUtc);
        }
        finally
        {
            try
            {
                Directory.Delete(migratedRoot, true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task CorruptOrMissingIndexRejectsDeleteAndIncrementsFailureCount()
    {
        string id = NewWorkspaceId();
        string key = id.ToLowerInvariant();
        string dir = CreateOrphanDirectory(id);

        File.WriteAllText(IndexPath, "{not-json");
        var corrupt = await _service.DeleteAsync(id);
        Assert.Equal("WORKSPACES_INDEX_UNAVAILABLE", corrupt.ErrorCode);
        Assert.False(corrupt.Deleted);
        Assert.False(corrupt.AlreadyAbsent);
        Assert.Equal(1, corrupt.ConsecutiveFailureCount);
        Assert.False(corrupt.ForceAlert);
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "history.db")));
        Assert.Equal(1, ReadState()!.FailureCounts[key]);

        File.Delete(IndexPath);
        var missing = await _service.DeleteAsync(id);
        Assert.Equal("WORKSPACES_INDEX_UNAVAILABLE", missing.ErrorCode);
        Assert.Equal(2, missing.ConsecutiveFailureCount);
        Assert.True(Directory.Exists(dir));
        Assert.Equal(2, ReadState()!.FailureCounts[key]);
    }

    private static void CreateJunction(string link, string target)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process =
            Process.Start(startInfo)
            ?? throw new InvalidOperationException("Unable to start mklink.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"mklink failed: {stdout} {stderr}");
    }
}
