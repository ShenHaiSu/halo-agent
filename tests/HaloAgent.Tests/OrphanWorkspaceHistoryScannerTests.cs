using System.Diagnostics;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>孤儿历史库只读扫描的判定规则与边界 fixture。</summary>
[Collection("Serial-HaloLogger")]
public sealed class OrphanWorkspaceHistoryScannerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly OrphanWorkspaceHistoryScanner _scanner;

    public OrphanWorkspaceHistoryScannerTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloOrphanScan_" + Guid.NewGuid().ToString("N")
        );
        _bootstrapRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloOrphanScanBoot_" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _scanner = new OrphanWorkspaceHistoryScanner(_storage, new SessionRepository(_storage));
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

    private void WriteIndex(IReadOnlyList<WorkspaceInfo> workspaces) =>
        File.WriteAllText(
            IndexPath,
            JsonSerializer.Serialize(workspaces, HaloJsonOptions.IndentedCamelCase)
        );

    private string CreateSessionDirectory(string workspaceId)
    {
        string path = Path.Combine(_storage.SessionsDirectory, workspaceId);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task OrphanWithHistoryDbSumsFourTopLevelFilesAndKeepsDefaults()
    {
        string id = NewWorkspaceId();
        string dir = CreateSessionDirectory(id);
        File.WriteAllBytes(Path.Combine(dir, "history.db"), new byte[100]);
        File.WriteAllBytes(_storage.GetWorkspaceBackupPath(id), new byte[40]);
        File.WriteAllBytes(_storage.GetWorkspaceDbWalPath(id), new byte[20]);
        File.WriteAllBytes(_storage.GetWorkspaceDbShmPath(id), new byte[10]);
        string nested = Path.Combine(dir, "sess_20261225_abcdef");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "ignored.bin"), new byte[999]);
        string indexBefore = File.ReadAllText(IndexPath);

        var result = await _scanner.ScanAsync();

        var item = Assert.Single(result.Items);
        Assert.Equal(id, item.WorkspaceId);
        Assert.Equal(_storage.GetWorkspaceDbPath(id), item.DatabasePath);
        Assert.Equal(170, item.SizeBytes);
        Assert.Equal(0, item.ConsecutiveFailureCount);
        Assert.False(item.ForceAlert);
        Assert.True(DateTime.TryParse(item.DetectedAtUtc, out _));
        Assert.True(DateTime.TryParse(result.ScannedAtUtc, out _));
        Assert.Null(result.SkippedReason);
        Assert.Empty(result.Snoozes);
        Assert.Equal(indexBefore, File.ReadAllText(IndexPath));
    }

    [Fact]
    public async Task SessionsIndexFileOrSessionSubdirectoryQualifiesAsHistorySignature()
    {
        string byIndex = NewWorkspaceId();
        string bySession = NewWorkspaceId();
        File.WriteAllText(
            Path.Combine(CreateSessionDirectory(byIndex), "sessions-index.json"),
            "[]"
        );
        Directory.CreateDirectory(
            Path.Combine(CreateSessionDirectory(bySession), "sess_20261225_123456")
        );

        var result = await _scanner.ScanAsync();

        Assert.Equal(
            new[] { byIndex, bySession }.OrderBy(x => x, StringComparer.OrdinalIgnoreCase),
            result.Items.Select(x => x.WorkspaceId)
        );
    }

    [Fact]
    public async Task EmptyTemporaryAndInvalidIdDirectoriesAreSkipped()
    {
        string orphanId = NewWorkspaceId();
        File.WriteAllBytes(
            Path.Combine(CreateSessionDirectory(orphanId), "history.db"),
            new byte[1]
        );
        CreateSessionDirectory("ws_0123456789.tmp");
        CreateSessionDirectory("backup_20261225");
        CreateSessionDirectory("ws_ABCDEF1234");
        CreateSessionDirectory("ws_012345678");
        CreateSessionDirectory("ws_01234567890");

        var result = await _scanner.ScanAsync();

        Assert.Equal(orphanId, Assert.Single(result.Items).WorkspaceId);
    }

    [Fact]
    public async Task RegisteredIdMatchingOnlyByCaseIsNotAnOrphan()
    {
        string registered = "ws_0123456789";
        string orphanId = NewWorkspaceId();
        File.WriteAllBytes(
            Path.Combine(CreateSessionDirectory(registered), "history.db"),
            new byte[8]
        );
        File.WriteAllBytes(
            Path.Combine(CreateSessionDirectory(orphanId), "history.db"),
            new byte[8]
        );
        WriteIndex(
            new[]
            {
                new WorkspaceInfo { Id = "WS_0123456789", Name = "live" }
            }
        );

        var result = await _scanner.ScanAsync();

        Assert.Equal(orphanId, Assert.Single(result.Items).WorkspaceId);
    }

    [Fact]
    public async Task CorruptOrMissingIndexSkipsEntireScan()
    {
        string orphanId = NewWorkspaceId();
        File.WriteAllBytes(
            Path.Combine(CreateSessionDirectory(orphanId), "history.db"),
            new byte[8]
        );

        File.WriteAllText(IndexPath, "{not-json");
        var corrupt = await _scanner.ScanAsync();
        Assert.Empty(corrupt.Items);
        Assert.Equal("WORKSPACES_INDEX_UNAVAILABLE", corrupt.SkippedReason);

        File.Delete(IndexPath);
        var missing = await _scanner.ScanAsync();
        Assert.Empty(missing.Items);
        Assert.Equal("WORKSPACES_INDEX_UNAVAILABLE", missing.SkippedReason);
    }

    [Fact]
    public async Task MissingSessionsDirectoryIsNormalEmptyResult()
    {
        Directory.Delete(_storage.SessionsDirectory, true);

        var result = await _scanner.ScanAsync();

        Assert.Empty(result.Items);
        Assert.Null(result.SkippedReason);
        Assert.Empty(result.Snoozes);
        Assert.True(DateTime.TryParse(result.ScannedAtUtc, out _));
    }

    [Fact]
    public async Task ReparsePointDirectoryIsSkippedAndLogged()
    {
        string target = Path.Combine(_tempRoot, "outside-target");
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, "history.db"), new byte[64]);
        string linkId = NewWorkspaceId();
        string link = Path.Combine(_storage.SessionsDirectory, linkId);
        CreateJunction(link, target);

        HaloLogger.Initialize(_storage.LogsDirectory);
        string logDirectory = HaloLogger.CurrentLogsDirectory;

        var result = await _scanner.ScanAsync();
        await HaloLogger.FlushAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(result.Items);
        string logPath = Path.Combine(logDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");
        Assert.True(File.Exists(logPath));
        string content = File.ReadAllText(logPath);
        Assert.Contains(linkId, content);
        Assert.Contains("reparse point", content.ToLowerInvariant());
    }

    [Fact]
    public async Task UnstatableTopLevelFileDoesNotFailSizeEstimate()
    {
        string id = NewWorkspaceId();
        string dir = CreateSessionDirectory(id);
        File.WriteAllBytes(Path.Combine(dir, "history.db"), new byte[100]);
        File.WriteAllBytes(_storage.GetWorkspaceBackupPath(id), new byte[50]);
        File.WriteAllBytes(_storage.GetWorkspaceDbWalPath(id), new byte[25]);
        Directory.CreateDirectory(_storage.GetWorkspaceDbShmPath(id));

        var result = await _scanner.ScanAsync();

        Assert.Equal(175, Assert.Single(result.Items).SizeBytes);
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
