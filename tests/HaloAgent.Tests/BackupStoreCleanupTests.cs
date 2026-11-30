#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Tools.BuiltIn;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>工具备份目录清理原语：清空/按保留期清理/取消/并发的回归覆盖。</summary>
// 与配额静态改动用例同集合串行，避免并行下 GlobalQuotaBytes 被临时改写污染。
[Collection("Serial-BackupQuota")]
public sealed class BackupStoreCleanupTests : IDisposable
{
    private readonly string _root;
    private const string WorkspaceId = "cleanup_ws";
    private const string SessionId = "cleanup_sess";

    public BackupStoreCleanupTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"BackupCleanup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 临时目录残留不影响测试结论
        }
    }

    private string WriteBackupFile(string name, string content = "original content\n")
    {
        string src = Path.Combine(_root, name);
        File.WriteAllText(src, content);
        var result = BackupStore.WriteBackup(src, _root, WorkspaceId, SessionId, "cleanup-test");
        Assert.NotNull(result.BakPath);
        return result.BakPath!;
    }

    [Fact(DisplayName = "清空全部后 backups 目录仍存在且为空，配额统计归零")]
    public void CleanupAll_LeavesEmptyBackupsRoot()
    {
        WriteBackupFile("doc-a.txt");
        WriteBackupFile("doc-b.txt");
        string backupsRoot = Path.Combine(_root, "backups");
        Assert.True(Directory.Exists(backupsRoot));
        Assert.True(BackupStore.GetGlobalBackupBytes(_root) > 0);

        var result = BackupStore.CleanupAll(_root);

        Assert.True(result.Success, result.ErrorCode);
        Assert.True(result.DeletedCount >= 2);
        Assert.True(result.FreedBytes > 0);
        Assert.True(Directory.Exists(backupsRoot), "清空后必须保留 backups 目录骨架");
        Assert.Empty(Directory.EnumerateFileSystemEntries(backupsRoot));
        Assert.Equal(0, BackupStore.GetGlobalBackupBytes(_root));
    }

    [Fact(DisplayName = "目录不存在时清空返回 BACKUP_DIR_MISSING 且不抛")]
    public void CleanupAll_WhenMissing_ReturnsDirMissing()
    {
        string missingRoot = Path.Combine(_root, "no_such_root");
        var result = BackupStore.CleanupAll(missingRoot);
        Assert.True(result.Success);
        Assert.Equal(0, result.DeletedCount);
        Assert.Equal("BACKUP_DIR_MISSING", result.ErrorCode);
    }

    [Fact(DisplayName = "按保留期清理只删过期备份，未过期备份索引仍可回查")]
    public void CleanupOlderThan_KeepsFreshBackupAndIndex()
    {
        string expiredBak = WriteBackupFile("expired.txt", "expired content\n");
        string freshBak = WriteBackupFile("fresh.txt", "fresh content\n");
        string sessionDir = BackupStore.SessionBackupDir(_root, WorkspaceId, SessionId);

        // 仅把其中一个备份标记为过期
        File.SetLastWriteTimeUtc(expiredBak, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(freshBak, DateTime.UtcNow);

        var result = BackupStore.CleanupOlderThan(_root, 7);

        Assert.True(result.Success, result.ErrorCode);
        Assert.False(File.Exists(expiredBak), "过期备份应被删除");
        Assert.False(File.Exists(expiredBak + ".meta.json"), "过期 meta 应一并删除");
        Assert.True(File.Exists(freshBak), "未过期备份应保留");

        // 未过期备份仍可通过 index.json 精确回查原路径
        string? original = BackupStore.LookupOriginal(sessionDir, Path.GetFileName(freshBak));
        Assert.Equal(Path.Combine(_root, "fresh.txt"), original);

        // 过期备份的索引条目被移除
        string? removedOriginal = BackupStore.LookupOriginal(
            sessionDir,
            Path.GetFileName(expiredBak)
        );
        Assert.Null(removedOriginal);
    }

    [Fact(DisplayName = "取消令牌在遍历中途触发返回 DELETE_CANCELLED，已删不回滚")]
    public void CleanupAll_WhenCancelled_ReturnsCancelled()
    {
        WriteBackupFile("cancelled.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = BackupStore.CleanupAll(_root, cts.Token);

        Assert.False(result.Success);
        Assert.Equal("DELETE_CANCELLED", result.ErrorCode);
    }

    [Fact(DisplayName = "写入与清空并发交错不抛未处理异常、不残留半文件")]
    public async Task WriteAndCleanup_Concurrently_NoLeakedTempFiles()
    {
        string src = Path.Combine(_root, "concurrent.txt");
        File.WriteAllText(src, "concurrent content\n");

        Task writer = Task.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    BackupStore.WriteBackup(src, _root, WorkspaceId, SessionId, "concurrent");
                }
                catch (InvalidOperationException ex)
                    when (ex.Message.Contains(BackupStore.QuotaExceededCode))
                {
                    // 配额拒绝是预期语义，不算异常穿透
                }
            }
        });
        Task cleaner = Task.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                var result = BackupStore.CleanupAll(_root);
                Assert.True(result.Success, result.ErrorCode);
            }
        });

        await Task.WhenAll(writer, cleaner);

        string backupsRoot = Path.Combine(_root, "backups");
        if (Directory.Exists(backupsRoot))
        {
            Assert.Empty(
                Directory.EnumerateFiles(backupsRoot, "*.tmp", SearchOption.AllDirectories)
            );
        }
    }
}
