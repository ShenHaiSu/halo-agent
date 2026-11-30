using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Host.Desktop.Tools.BuiltIn;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>配额自愈三级阶梯（L1 超额 → L2 孤儿 → L3 拒绝）与索引一致性验收。</summary>
public sealed class BackupQuotaSelfHealTests : IDisposable
{
    private readonly List<string> _tempRoots = new();
    private readonly string _root;
    private readonly string _srcDir;

    public BackupQuotaSelfHealTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "HaloBackupTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _tempRoots.Add(_root);
        _srcDir = Path.Combine(_root, "src");
        Directory.CreateDirectory(_srcDir);
    }

    private string NewSource(string name, int bytes)
    {
        string f = Path.Combine(_srcDir, name);
        File.WriteAllText(f, new string('x', bytes), new UTF8Encoding(false));
        return f;
    }

    private static void WriteRawBak(string dir, string name, int bytes)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), new string('y', bytes));
    }

    // ===== L3：无超额无孤儿仍拒绝 =====

    [Fact]
    public void 配额不足_无超额无孤儿_仍拒绝()
    {
        long savedQuota = BackupStore.GlobalQuotaBytes;
        int savedKeep = BackupStore.KeepPerSession;
        try
        {
            BackupStore.GlobalQuotaBytes = 10;
            BackupStore.KeepPerSession = 50;
            string f = NewSource("q.txt", 100);
            var ex = Assert.Throws<InvalidOperationException>(
                () => BackupStore.WriteBackup(f, _root, "ws", "sess", "t")
            );
            Assert.Contains("BACKUP_QUOTA_EXCEEDED", ex.Message);
        }
        finally
        {
            BackupStore.GlobalQuotaBytes = savedQuota;
            BackupStore.KeepPerSession = savedKeep;
        }
    }

    // ===== L1：超额回收后写盘成功 =====

    [Fact]
    public void 超额回收后写盘成功()
    {
        long savedQuota = BackupStore.GlobalQuotaBytes;
        int savedKeep = BackupStore.KeepPerSession;
        try
        {
            string dir = Path.Combine(_root, "backups", "ws", "sess");
            // 60 个超额备份，每个 10 字节 = 600 字节
            for (int i = 0; i < 60; i++)
                WriteRawBak(dir, $"old{i:D3}.bak", 10);
            BackupStore.KeepPerSession = 50;
            BackupStore.GlobalQuotaBytes = 550; // 600 > 550，需先压到 50 个(500) 才能写 10 字节
            string f = NewSource("l1.txt", 10);

            var (bakPath, _, _) = BackupStore.WriteBackup(f, _root, "ws", "sess", "t");
            Assert.NotNull(bakPath);
            // 压到 50 + 新增 1 = 51，但配额 550 只允许 55 个 10 字节；实际保留 50 个旧 + 1 新 = 510
            int count = Directory.GetFiles(dir, "*.bak").Length;
            Assert.True(count <= 55, $"实际 {count} 个，应被压到配额内");
            // 索引无残留：index.json 不含已删的 old000
            string indexPath = Path.Combine(dir, "index.json");
            if (File.Exists(indexPath))
            {
                string json = File.ReadAllText(indexPath);
                Assert.DoesNotContain("old000", json);
            }
        }
        finally
        {
            BackupStore.GlobalQuotaBytes = savedQuota;
            BackupStore.KeepPerSession = savedKeep;
        }
    }

    // ===== L2：孤儿回收后写盘成功 =====

    [Fact]
    public void 孤儿回收后写盘成功()
    {
        long savedQuota = BackupStore.GlobalQuotaBytes;
        int savedKeep = BackupStore.KeepPerSession;
        try
        {
            string orphanDir = Path.Combine(_root, "backups", "ws_gone", "sess");
            for (int i = 0; i < 10; i++)
                WriteRawBak(orphanDir, $"o{i}.bak", 10); // 100 字节孤儿
            BackupStore.KeepPerSession = 50;
            BackupStore.GlobalQuotaBytes = 105; // 100 孤儿 + 新 10 > 105，需清孤儿
            string f = NewSource("l2.txt", 10);

            var liveWs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws" };
            var liveSess = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ws|sess" };
            var (bakPath, _, _) = BackupStore.WriteBackup(
                f,
                _root,
                "ws",
                "sess",
                "t",
                liveWs,
                liveSess
            );
            Assert.NotNull(bakPath);
            Assert.False(Directory.Exists(orphanDir));
        }
        finally
        {
            BackupStore.GlobalQuotaBytes = savedQuota;
            BackupStore.KeepPerSession = savedKeep;
        }
    }

    // ===== liveSessionKeys 为 null 只做 L1 =====

    [Fact]
    public void liveSessionKeys为null_只做L1()
    {
        long savedQuota = BackupStore.GlobalQuotaBytes;
        int savedKeep = BackupStore.KeepPerSession;
        try
        {
            string orphanDir = Path.Combine(_root, "backups", "ws_gone", "sess");
            WriteRawBak(orphanDir, "o.bak", 10);
            BackupStore.KeepPerSession = 50;
            BackupStore.GlobalQuotaBytes = 5; // 极小，L1 无超额可删，L2 不判孤儿 → 拒绝
            string f = NewSource("null.txt", 10);

            var ex = Assert.Throws<InvalidOperationException>(
                () => BackupStore.WriteBackup(f, _root, "ws", "sess", "t", null, null)
            );
            Assert.Contains("BACKUP_QUOTA_EXCEEDED", ex.Message);
            // 孤儿未被清（只做 L1）
            Assert.True(Directory.Exists(orphanDir));
        }
        finally
        {
            BackupStore.GlobalQuotaBytes = savedQuota;
            BackupStore.KeepPerSession = savedKeep;
        }
    }

    // ===== 自救后 used 重算 =====

    [Fact]
    public void 自救后used重算()
    {
        long savedQuota = BackupStore.GlobalQuotaBytes;
        int savedKeep = BackupStore.KeepPerSession;
        try
        {
            string dir = Path.Combine(_root, "backups", "ws", "sess");
            for (int i = 0; i < 60; i++)
                WriteRawBak(dir, $"old{i:D3}.bak", 10);
            BackupStore.KeepPerSession = 50;
            // 配额 510：600 超，压到 500 后加 10 = 510 恰好不超
            BackupStore.GlobalQuotaBytes = 510;
            string f = NewSource("recalc.txt", 10);

            var (bakPath, _, _) = BackupStore.WriteBackup(f, _root, "ws", "sess", "t");
            Assert.NotNull(bakPath); // 自救后重算 used=500，写盘成功
        }
        finally
        {
            BackupStore.GlobalQuotaBytes = savedQuota;
            BackupStore.KeepPerSession = savedKeep;
        }
    }

    public void Dispose()
    {
        BackupStore.GlobalQuotaBytes = 500L * 1024 * 1024;
        BackupStore.KeepPerSession = 50;
        foreach (var root in _tempRoots)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响结论
            }
        }
    }
}
