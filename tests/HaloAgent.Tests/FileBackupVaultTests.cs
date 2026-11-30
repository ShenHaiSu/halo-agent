using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>文件备份清理原语层验收：路径安全 / Sweep 口径 / 孤儿 / 失败不中断 / 取消 / Prune 委托。</summary>
public sealed class FileBackupVaultTests : IDisposable
{
    private readonly List<string> _tempRoots = new();

    private string CreateDataRoot()
    {
        var temp = Path.Combine(
            Path.GetTempPath(),
            "HaloBackupTests",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(temp);
        _tempRoots.Add(temp);
        return temp;
    }

    private static void WriteBak(string dir, string name, int bytes, DateTime? mtime = null)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, new string('x', bytes));
        File.WriteAllText(path + ".meta.json", "{}");
        if (mtime.HasValue)
            File.SetLastWriteTimeUtc(path, mtime.Value);
    }

    private static void WriteIndex(string dir, params string[] bakNames)
    {
        string json = "[" + string.Join(",", bakNames.Select(n => $"{{\"Bak\":\"{n}\"}}")) + "]";
        File.WriteAllText(Path.Combine(dir, "index.json"), json);
    }

    // ===== 路径安全 =====

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\abs")]
    public void TryResolveSessionDir_拒绝路径穿越(string bad)
    {
        string root = CreateDataRoot();
        Assert.False(FileBackupVault.TryResolveSessionDir(root, bad, "sess", out _));
        Assert.False(FileBackupVault.TryResolveSessionDir(root, "ws", bad, out _));
    }

    [Fact]
    public void TryResolveSessionDir_正常解析()
    {
        string root = CreateDataRoot();
        Assert.True(FileBackupVault.TryResolveSessionDir(root, "ws", "sess", out string dir));
        Assert.Equal(Path.Combine(root, "backups", "ws", "sess"), dir);
    }

    // ===== Sweep 口径 =====

    [Fact]
    public void Sweep_DryRun_只统计不删()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "a.bak", 100, DateTime.UtcNow.AddDays(-100));

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        var result = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Expired,
            30,
            dryRun: true,
            liveWs,
            liveSess,
            CancellationToken.None
        );

        Assert.True(result.Report.MatchedFiles > 0);
        Assert.Equal(0, result.Report.DeletedFiles);
        Assert.Equal(0, result.Report.FreedBytes);
        Assert.True(File.Exists(Path.Combine(dir, "a.bak")));
    }

    [Fact]
    public void Sweep_真删_Deleted等于Matched()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "a.bak", 100, DateTime.UtcNow.AddDays(-100));
        WriteBak(dir, "b.bak", 200, DateTime.UtcNow.AddDays(-100));

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        var dry = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Expired,
            30,
            dryRun: true,
            liveWs,
            liveSess,
            CancellationToken.None
        );
        var real = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Expired,
            30,
            dryRun: false,
            liveWs,
            liveSess,
            CancellationToken.None
        );

        Assert.Equal(dry.Report.MatchedFiles, real.Report.DeletedFiles);
        Assert.Equal(dry.Report.MatchedBytes, real.Report.FreedBytes);
        Assert.False(File.Exists(Path.Combine(dir, "a.bak")));
    }

    [Fact]
    public void Sweep_口径_不含Meta与Index()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "a.bak", 128, DateTime.UtcNow.AddDays(-100));
        WriteIndex(dir, "a.bak");

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        var result = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Expired,
            30,
            dryRun: true,
            liveWs,
            liveSess,
            CancellationToken.None
        );

        Assert.Equal(1, result.Report.ScannedFiles);
        Assert.Equal(128, result.Report.ScannedBytes);
    }

    // ===== 孤儿 =====

    [Fact]
    public void Sweep_孤儿_整目录删除()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws_gone", "sess");
        WriteBak(dir, "a.bak", 100, DateTime.UtcNow);

        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Orphan,
            30,
            dryRun: false,
            empty,
            empty,
            CancellationToken.None
        );

        Assert.Equal(1, result.Report.RemovedOrphanDirs);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Sweep_孤儿优先于过期()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws_gone", "sess");
        // 文件既过期又目录孤儿：只应计一次（整目录命中）
        WriteBak(dir, "a.bak", 100, DateTime.UtcNow.AddDays(-100));

        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.ExpiredAndOrphan,
            30,
            dryRun: true,
            empty,
            empty,
            CancellationToken.None
        );

        // 孤儿优先：整目录命中只计一次，不重复计入过期（dryRun 下 RemovedOrphanDirs 恒 0）
        Assert.Equal(0, result.Report.RemovedOrphanDirs);
        Assert.Equal(1, result.Report.MatchedFiles);
    }

    // ===== 失败不中断 =====

    [Fact]
    public void Sweep_单文件失败_不中断()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "locked.bak", 100, DateTime.UtcNow.AddDays(-100));
        WriteBak(dir, "free.bak", 100, DateTime.UtcNow.AddDays(-100));
        string lockedPath = Path.Combine(dir, "locked.bak");
        File.SetAttributes(lockedPath, FileAttributes.ReadOnly);

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        var result = FileBackupVault.Sweep(
            root,
            FileBackupCleanupScope.Expired,
            30,
            dryRun: false,
            liveWs,
            liveSess,
            CancellationToken.None
        );

        Assert.True(result.Report.FailedEntries >= 1);
        Assert.True(File.Exists(lockedPath));
        Assert.False(File.Exists(Path.Combine(dir, "free.bak")));
        File.SetAttributes(lockedPath, FileAttributes.Normal);
    }

    // ===== 取消 =====

    [Fact]
    public void Sweep_取消_抛OperationCanceled()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "a.bak", 100, DateTime.UtcNow.AddDays(-100));

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(
            () =>
                FileBackupVault.Sweep(
                    root,
                    FileBackupCleanupScope.Expired,
                    30,
                    dryRun: false,
                    liveWs,
                    liveSess,
                    cts.Token
                )
        );
    }

    // ===== SweepSession =====

    [Fact]
    public void SweepSession_保留keep个按mtime()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        Directory.CreateDirectory(dir);
        var now = DateTime.UtcNow;
        for (int i = 0; i < 60; i++)
            WriteBak(dir, $"b{i:D3}.bak", 10, now.AddMinutes(-i));

        var result = FileBackupVault.SweepSession(dir, keep: 50, dryRun: false);
        var remaining = Directory.GetFiles(dir, "*.bak");
        Assert.Equal(50, remaining.Length);
        Assert.Equal(10, result.Report.DeletedFiles);
        // 最旧的 10 个（b050..b059）应被删
        Assert.DoesNotContain(remaining, f => f.Contains("b059"));
    }

    // ===== 删除幂等 =====

    [Fact]
    public void DeleteSessionDir_幂等()
    {
        string root = CreateDataRoot();
        Assert.True(
            FileBackupVault.DeleteSessionDir(root, "ws", "sess", CancellationToken.None, out _)
        );
    }

    [Fact]
    public void DeleteWorkspaceDir_递归删空()
    {
        string root = CreateDataRoot();
        string dir = Path.Combine(root, "backups", "ws", "sess");
        WriteBak(dir, "a.bak", 10);

        Assert.True(FileBackupVault.DeleteWorkspaceDir(root, "ws", CancellationToken.None, out _));
        Assert.False(Directory.Exists(Path.Combine(root, "backups", "ws")));
    }

    // ===== ReclaimForQuota =====

    [Fact]
    public void ReclaimForQuota_只删超额与孤儿()
    {
        string root = CreateDataRoot();
        // 活跃会话：5 个备份（keep=3，超额 2 个应删）
        string active = Path.Combine(root, "backups", "ws", "sess");
        for (int i = 0; i < 5; i++)
            WriteBak(active, $"a{i}.bak", 10, DateTime.UtcNow.AddMinutes(-i));
        // 孤儿会话：2 个备份（整目录删）
        string orphan = Path.Combine(root, "backups", "ws_gone", "sess");
        WriteBak(orphan, "o.bak", 10, DateTime.UtcNow);

        var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
        var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
        long freed = FileBackupVault.ReclaimForQuota(root, 3, liveWs, liveSess, out _);

        Assert.True(freed > 0);
        Assert.Equal(3, Directory.GetFiles(active, "*.bak").Length);
        Assert.False(Directory.Exists(orphan));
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
                // 临时目录清理失败不影响测试结论
            }
        }
    }
}
