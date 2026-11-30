using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;
using Host.Desktop.Tools.BuiltIn;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>清理编排与桥接验收：scope 口径 / 参数校验 / 忙态 / 索引重建 / 事件落盘。</summary>
public sealed class FileBackupCleanupServiceTests : IDisposable
{
    private readonly List<string> _tempRoots = new();
    private readonly StoragePathManager _storage;
    private readonly SessionRepository _repo;
    private readonly string _root;

    public FileBackupCleanupServiceTests()
    {
        var temp = Path.Combine(
            Path.GetTempPath(),
            "HaloBackupTests",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(temp);
        _tempRoots.Add(temp);
        var bootstrap = Path.Combine(temp, "bootstrap.json");
        _root = Path.Combine(temp, "DataRoot");
        var fallback = Path.Combine(temp, "Fallback");
        _storage = StoragePathManager.Initialize(bootstrap, _root, fallback);
        _repo = new SessionRepository(_storage);
    }

    private void WriteBak(string ws, string sess, string name, int bytes, DateTime? mtime = null)
    {
        string dir = Path.Combine(_root, "backups", ws, sess);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, new string('x', bytes));
        File.WriteAllText(path + ".meta.json", "{}");
        if (mtime.HasValue)
            File.SetLastWriteTimeUtc(path, mtime.Value);
    }

    private async Task SeedLiveAsync(string wsId, string sessId)
    {
        await _repo.SaveWorkspacesIndexAsync(
            new List<WorkspaceInfo>
            {
                new() { Id = wsId, RootPath = _root }
            },
            CancellationToken.None
        );
        await _repo.SaveSessionsIndexAsync(
            wsId,
            new List<SessionMetadata> { new() { Id = sessId } },
            CancellationToken.None
        );
    }

    // ===== 三种 scope 口径 =====

    [Fact]
    public async Task 三种scope的Matched口径()
    {
        await SeedLiveAsync("ws", "sess");
        WriteBak("ws", "sess", "expired.bak", 100, DateTime.UtcNow.AddDays(-100));
        WriteBak("ws", "sess", "fresh.bak", 100, DateTime.UtcNow);
        WriteBak("ws_gone", "sess", "orphan.bak", 100, DateTime.UtcNow);

        var svc = new FileBackupCleanupService(_storage, _repo);

        var expired = await svc.CleanupAsync(
            new FileBackupCleanupRequest
            {
                Scope = FileBackupCleanupScope.Expired,
                RetentionDays = 30,
                DryRun = true,
            }
        );
        Assert.Equal(1, expired.MatchedFiles); // 仅 expired.bak

        var orphan = await svc.CleanupAsync(
            new FileBackupCleanupRequest { Scope = FileBackupCleanupScope.Orphan, DryRun = true, }
        );
        Assert.Equal(1, orphan.MatchedFiles); // 仅 orphan.bak
        Assert.Equal(0, orphan.RetentionDays);

        var both = await svc.CleanupAsync(
            new FileBackupCleanupRequest
            {
                Scope = FileBackupCleanupScope.ExpiredAndOrphan,
                RetentionDays = 30,
                DryRun = true,
            }
        );
        Assert.Equal(2, both.MatchedFiles); // expired + orphan
    }

    // ===== 参数校验 =====

    [Theory]
    [InlineData(0)]
    [InlineData(9999)]
    public async Task retentionDays越界(int days)
    {
        var svc = new FileBackupCleanupService(_storage, _repo);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () =>
                svc.CleanupAsync(
                    new FileBackupCleanupRequest { RetentionDays = days, DryRun = true }
                )
        );
        Assert.Equal("INVALID_RETENTION_DAYS", ex.Message);
    }

    // ===== 忙态 =====

    [Fact]
    public async Task 忙态拒绝()
    {
        var svc = new FileBackupCleanupService(_storage, _repo);
        var gate = WorkspaceDatabaseMaintenance.GetMaintenanceLock("maintenance:backups");
        await gate.WaitAsync(1, CancellationToken.None);
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    svc.CleanupAsync(
                        new FileBackupCleanupRequest { RetentionDays = 30, DryRun = true }
                    )
            );
            Assert.Equal("STORAGE_MAINTENANCE_BUSY", ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    // ===== 索引重建 =====

    [Fact]
    public async Task 清理后LookupOriginal返回null()
    {
        await SeedLiveAsync("ws", "sess");
        string dir = Path.Combine(_root, "backups", "ws", "sess");
        WriteBak("ws", "sess", "old.bak", 100, DateTime.UtcNow.AddDays(-100));
        File.WriteAllText(
            Path.Combine(dir, "index.json"),
            "[{\"Bak\":\"old.bak\",\"Src\":\"C:/orig.txt\",\"Sha256\":\"h\",\"At\":\"t\"}]"
        );
        Assert.NotNull(BackupStore.LookupOriginal(dir, "old.bak"));

        var svc = new FileBackupCleanupService(_storage, _repo);
        var report = await svc.CleanupAsync(
            new FileBackupCleanupRequest
            {
                Scope = FileBackupCleanupScope.Expired,
                RetentionDays = 30,
                DryRun = false,
            }
        );
        Assert.True(report.DeletedFiles > 0, $"DeletedFiles={report.DeletedFiles}");
        Assert.Null(BackupStore.LookupOriginal(dir, "old.bak"));
    }

    // ===== 事件落盘 =====

    [Fact]
    public async Task 事件落盘字段齐全()
    {
        await SeedLiveAsync("ws", "sess");
        WriteBak("ws", "sess", "old.bak", 100, DateTime.UtcNow.AddDays(-100));

        var svc = new FileBackupCleanupService(_storage, _repo);
        await svc.CleanupAsync(
            new FileBackupCleanupRequest
            {
                Scope = FileBackupCleanupScope.Expired,
                RetentionDays = 30,
                DryRun = false,
            }
        );

        var events = StorageEventStore.ReadRecent(_storage, 10);
        var evt = events.FirstOrDefault(e => e.Type == "storage:file-backup-cleaned");
        Assert.NotNull(evt);
        var json = System.Text.Json.JsonSerializer.Serialize(evt!.Payload);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("scope", out _));
        Assert.True(root.TryGetProperty("deletedFiles", out _));
        Assert.True(root.TryGetProperty("freedBytes", out _));
        Assert.True(root.TryGetProperty("removedOrphanDirs", out _));
    }

    public void Dispose()
    {
        foreach (var root in _tempRoots)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 忽略
            }
        }
    }
}
