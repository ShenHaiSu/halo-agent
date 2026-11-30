using System.Text.Json;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools.Safety;

namespace Host.Desktop.Tools.BuiltIn;

/// <summary>
/// need15 P2-2：备份存储（命名/prune/meta/恢复）。
/// 路径：&lt;DataRoot&gt;/backups/&lt;workspaceId&gt;/&lt;sessionId&gt;/yyyyMMdd-HHmmss-fff_&lt;hash16&gt;.bak + 同名 .meta.json + 会话 index.json
/// P0-2 先行复用：WriteBackup + Prune。
/// need22-P0 S4：tmp+Move+fsync 原子写、Prune 按 mtime、文件名 hash 定长 hex、
/// 全局配额 500MB（可配）、备份索引 index.json 精确回查（替代 GuessOriginal 文件名猜测）。
/// </summary>
internal static class BackupStore
{
    /// <summary>每会话最多保留备份数（单测可调，线上热调参考 AskUserGate 模式）。</summary>
    internal static int KeepPerSession = 50;

    /// <summary>need22-P0 S4：全局配额（默认 500MB，可配；超限 WriteBackup 抛 BACKUP_QUOTA_EXCEEDED）。</summary>
    internal static long GlobalQuotaBytes = 500L * 1024 * 1024;

    internal const string QuotaExceededCode = "BACKUP_QUOTA_EXCEEDED";

    private static readonly object _backupLock = new();

    internal sealed class BackupMeta
    {
        public string Src { get; set; } = string.Empty;
        public long Bytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public string? Tool { get; set; }
        public string At { get; set; } = string.Empty;
    }

    internal sealed class BackupIndexEntry
    {
        public string Bak { get; set; } = string.Empty;
        public string Src { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string? Tool { get; set; }
        public string At { get; set; } = string.Empty;
    }

    /// <summary>落盘前备份原文件。返回 (bak绝对路径, meta绝对路径, 原文件hash)。文件不存在则返回 (null,null,null)。</summary>
    internal static (string? BakPath, string? MetaPath, string? Hash) WriteBackup(
        string fullPath,
        string dataRoot,
        string workspaceId,
        string sessionId,
        string? tool = null
    )
    {
        if (!File.Exists(fullPath))
        {
            return (null, null, null);
        }

        byte[] bytes = File.ReadAllBytes(fullPath);
        string hash = FileToolShared.ComputeHash(bytes);
        string root = string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot;
        string ws = string.IsNullOrWhiteSpace(workspaceId) ? "ws" : workspaceId;
        string sess = string.IsNullOrWhiteSpace(sessionId) ? "sess" : sessionId;
        string dir = Path.Combine(root, "backups", ws, sess);
        Directory.CreateDirectory(dir);

        lock (_backupLock)
        {
            // need22-P0 S4：全局配额（超限拒绝并告警 BACKUP_QUOTA_EXCEEDED；调用方阻塞写盘）
            long used = GetGlobalBackupBytes(root);
            if (used + bytes.Length > GlobalQuotaBytes)
            {
                try
                {
                    HaloLogger.App.Warn(
                        $"[Backup] {QuotaExceededCode}：全局备份已用 {used} 字节，本次 +{bytes.Length} 将超配额 {GlobalQuotaBytes}。写入已阻塞。"
                    );
                }
                catch
                {
                    // 日志失败不影响拒绝语义
                }
                throw new InvalidOperationException(
                    $"{QuotaExceededCode}：备份配额超限（已用 {used} 字节/配额 {GlobalQuotaBytes} 字节）。已拒绝本次备份，写盘已中止以防无退路覆盖；请清理 <DataRoot>/backups 后重试。"
                );
            }

            // need22-P0 S4：文件名定长 hex（stamp + 内容 hash16，不再嵌入 basename，消除 GuessOriginal 歧义）
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string shortHash = hash.Length >= 16 ? hash.Substring(0, 16) : hash.PadRight(16, '0');
            string name = $"{stamp}_{shortHash}.bak";
            string bakPath = Path.Combine(dir, name);
            int dup = 0;
            while (File.Exists(bakPath) && dup < 1000)
            {
                dup++;
                bakPath = Path.Combine(dir, $"{stamp}_{shortHash}_{dup:D3}.bak");
            }

            // need22-P0 S4：tmp + Move + fsync 原子写（失败不留半文件）
            AtomicWriteBytes(bakPath, bytes);

            var meta = new BackupMeta
            {
                Src = fullPath,
                Bytes = bytes.Length,
                Sha256 = hash,
                Tool = tool,
                At = DateTime.UtcNow.ToString("o"),
            };
            string metaPath = bakPath + ".meta.json";
            AtomicWriteText(metaPath, JsonSerializer.Serialize(meta));

            // need22-P0 S4：疑似密钥落盘审计（备份字节保持原样以保 undo 精确，仅告警）
            try
            {
                string asText = System.Text.Encoding.UTF8.GetString(bytes);
                if (SecretScrubber.ContainsSecret(asText))
                {
                    HaloLogger.App.Warn($"[Backup] 备份 '{name}' 疑似含密钥明文（已原样保存以保可恢复，仅审计告警）。");
                }
            }
            catch
            {
                // 二进制内容跳过文本扫描
            }

            AppendIndex(
                dir,
                new BackupIndexEntry
                {
                    Bak = Path.GetFileName(bakPath),
                    Src = fullPath,
                    Sha256 = hash,
                    Tool = tool,
                    At = meta.At,
                }
            );

            Prune(dir, KeepPerSession);
            return (bakPath, metaPath, hash);
        }
    }

    /// <summary>超限按 mtime 删最旧，只保留 keep 个 .bak（含配套 .meta.json + index 条目）。</summary>
    internal static void Prune(string sessionDir, int keep)
    {
        if (keep < 0)
        {
            keep = 0;
        }

        if (!Directory.Exists(sessionDir))
        {
            return;
        }

        string[] baks = Directory.GetFiles(sessionDir, "*.bak");
        if (baks.Length <= keep)
        {
            return;
        }

        // need22-P0 S4：按 mtime（非文件名字典序）删旧
        Array.Sort(
            baks,
            (a, b) =>
            {
                DateTime ta,
                    tb;
                try
                {
                    ta = File.GetLastWriteTimeUtc(a);
                }
                catch
                {
                    ta = DateTime.MinValue;
                }
                try
                {
                    tb = File.GetLastWriteTimeUtc(b);
                }
                catch
                {
                    tb = DateTime.MinValue;
                }
                int c = ta.CompareTo(tb);
                return c != 0 ? c : string.Compare(a, b, StringComparison.Ordinal);
            }
        );
        var doomed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remove = baks.Length - keep;
        for (int i = 0; i < remove; i++)
        {
            doomed.Add(baks[i]);
            try
            {
                File.Delete(baks[i]);
            }
            catch { }

            try
            {
                string meta = baks[i] + ".meta.json";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                }
            }
            catch { }
        }

        if (doomed.Count > 0)
        {
            RebuildIndexAfterPrune(sessionDir, doomed);
        }
    }

    /// <summary>need22-P0 S4：按 bak 文件名在 index.json 精确回查原始路径（替代 GuessOriginal）。</summary>
    internal static string? LookupOriginal(string sessionDir, string bakFileName)
    {
        try
        {
            string indexPath = Path.Combine(sessionDir, "index.json");
            if (!File.Exists(indexPath))
            {
                return null;
            }

            string want = Path.GetFileName(bakFileName);
            // 反序列化精确匹配（属性名大小写与写入端一致；文件名忽略大小写，最新条目优先）
            List<BackupIndexEntry>? list;
            try
            {
                list = JsonSerializer.Deserialize<List<BackupIndexEntry>>(
                    File.ReadAllText(indexPath)
                );
            }
            catch
            {
                return null;
            }
            if (list == null || list.Count == 0)
            {
                return null;
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                var el = list[i];
                if (el == null)
                {
                    continue;
                }
                if (
                    string.Equals(el.Bak, want, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(el.Src)
                )
                {
                    return el.Src;
                }
            }
        }
        catch
        {
            // 索引损坏返回 null，调用方回退 meta/显式 restore_to
        }

        return null;
    }

    internal static string SessionBackupDir(string dataRoot, string workspaceId, string sessionId)
    {
        string root = string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot;
        return Path.Combine(
            root,
            "backups",
            string.IsNullOrWhiteSpace(workspaceId) ? "ws" : workspaceId,
            string.IsNullOrWhiteSpace(sessionId) ? "sess" : sessionId
        );
    }

    internal static long GetGlobalBackupBytes(string dataRoot)
    {
        try
        {
            string backupsRoot = Path.Combine(
                string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot,
                "backups"
            );
            if (!Directory.Exists(backupsRoot))
            {
                return 0;
            }

            long total = 0;
            foreach (
                string f in Directory.EnumerateFiles(
                    backupsRoot,
                    "*.bak",
                    SearchOption.AllDirectories
                )
            )
            {
                try
                {
                    total += new FileInfo(f).Length;
                }
                catch
                { /* 忽略竞态 */
                }
                if (total > GlobalQuotaBytes)
                {
                    break;
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static void AtomicWriteBytes(string finalPath, byte[] payload)
    {
        string? dir = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (
                var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough
                )
            )
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }

            // index.json / meta 为原地重写，目标可能已存在，需允许覆盖；bak 主体已由 dup 循环保证文件名唯一。
            File.Move(tempPath, finalPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // 忽略残留临时文件清理异常
            }
        }
    }

    private static void AtomicWriteText(string finalPath, string content)
    {
        AtomicWriteBytes(finalPath, new System.Text.UTF8Encoding(false).GetBytes(content));
    }

    private static void AppendIndex(string sessionDir, BackupIndexEntry entry)
    {
        try
        {
            string indexPath = Path.Combine(sessionDir, "index.json");
            System.Collections.Generic.List<BackupIndexEntry> list = new();
            if (File.Exists(indexPath))
            {
                try
                {
                    var old =
                        JsonSerializer.Deserialize<System.Collections.Generic.List<BackupIndexEntry>>(
                            File.ReadAllText(indexPath)
                        );
                    if (old != null)
                    {
                        list = old;
                    }
                }
                catch
                {
                    // 索引损坏则重建
                }
            }

            list.Add(entry);
            // 索引上限 1000 条（防无限膨胀；超限丢最旧）
            while (list.Count > 1000)
            {
                list.RemoveAt(0);
            }

            AtomicWriteText(indexPath, JsonSerializer.Serialize(list));
        }
        catch
        {
            // 索引失败不阻断备份主路径
        }
    }

    private static void RebuildIndexAfterPrune(string sessionDir, HashSet<string> removedFullPaths)
    {
        try
        {
            var removedNames = new HashSet<string>(
                removedFullPaths.Select(Path.GetFileName)!,
                StringComparer.OrdinalIgnoreCase
            );
            string indexPath = Path.Combine(sessionDir, "index.json");
            if (!File.Exists(indexPath))
            {
                return;
            }

            System.Collections.Generic.List<BackupIndexEntry>? list;
            try
            {
                list =
                    JsonSerializer.Deserialize<System.Collections.Generic.List<BackupIndexEntry>>(
                        File.ReadAllText(indexPath)
                    );
            }
            catch
            {
                return;
            }

            if (list == null || list.Count == 0)
            {
                return;
            }

            int before = list.Count;
            list.RemoveAll(e => e != null && removedNames.Contains(e.Bak));
            if (list.Count != before)
            {
                AtomicWriteText(indexPath, JsonSerializer.Serialize(list));
            }
        }
        catch
        {
            // 索引重建失败不阻断 prune
        }
    }

    /// <summary>解析 backups 根目录；空 dataRoot 退 Path.GetTempPath()，与 GetGlobalBackupBytes/SessionBackupDir 兜底一致。</summary>
    private static string BackupsRoot(string dataRoot)
    {
        string root = string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot;
        return Path.Combine(root, "backups");
    }

    /// <summary>一键清空工具备份目录内容（保留 backups 目录骨架）。删除文件数与释放字节如实上报，部分失败不伪造成功。</summary>
    internal static BackupCleanupResult CleanupAll(string dataRoot, CancellationToken ct = default)
    {
        string backupsRoot = BackupsRoot(dataRoot);
        if (!Directory.Exists(backupsRoot))
        {
            return new BackupCleanupResult
            {
                Success = true,
                DeletedCount = 0,
                FreedBytes = 0,
                ErrorCode = "BACKUP_DIR_MISSING",
            };
        }

        long freedBytes = 0;
        int deletedCount = 0;
        int failedCount = 0;

        lock (_backupLock)
        {
            try
            {
                // 先删一级子目录（workspace 层），递归删除其下 session 备份、meta 与索引
                string[] workspaceDirs;
                try
                {
                    workspaceDirs = Directory.GetDirectories(backupsRoot);
                }
                catch (Exception ex)
                {
                    HaloLogger.App.Error("CleanupAll: enumerate backups root failed", ex);
                    return new BackupCleanupResult
                    {
                        Success = false,
                        ErrorCode = "BACKUP_DELETE_FAILED",
                    };
                }

                foreach (string wsDir in workspaceDirs)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return CancelledCleanup(freedBytes, deletedCount, failedCount);
                    }

                    (long freed, int deleted, int failed) = DeleteTree(wsDir, ct);
                    freedBytes += freed;
                    deletedCount += deleted;
                    failedCount += failed;
                }

                // 删除根下散落文件（历史脏数据兜底）
                string[] looseFiles;
                try
                {
                    looseFiles = Directory.GetFiles(backupsRoot);
                }
                catch (Exception ex)
                {
                    HaloLogger.App.Error("CleanupAll: enumerate loose files failed", ex);
                    return new BackupCleanupResult
                    {
                        Success = false,
                        ErrorCode = "BACKUP_DELETE_FAILED",
                    };
                }

                foreach (string file in looseFiles)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return CancelledCleanup(freedBytes, deletedCount, failedCount);
                    }

                    (long freed, int deleted, int failed) = DeleteFile(file, isBackupBody: false);
                    freedBytes += freed;
                    deletedCount += deleted;
                    failedCount += failed;
                }

                // 保留骨架：删除后兜底重建根目录
                Directory.CreateDirectory(backupsRoot);
            }
            catch (Exception ex)
            {
                HaloLogger.App.Error("CleanupAll failed", ex);
                return new BackupCleanupResult
                {
                    Success = false,
                    ErrorCode = "BACKUP_DELETE_FAILED",
                };
            }
        }

        HaloLogger.App.Info(
            $"[Backup] cleanup scope=all deleted={deletedCount} failed={failedCount} freedBytes={freedBytes}"
        );
        return BuildResult(freedBytes, deletedCount, failedCount);
    }

    /// <summary>按 mtime 清理早于保留期的工具备份（保留天数夹紧到 [1,365]），未过期备份及其索引保留。</summary>
    internal static BackupCleanupResult CleanupOlderThan(
        string dataRoot,
        int retentionDays,
        CancellationToken ct = default
    )
    {
        if (retentionDays < 1)
        {
            retentionDays = 1;
        }
        else if (retentionDays > 365)
        {
            retentionDays = 365;
        }

        string backupsRoot = BackupsRoot(dataRoot);
        if (!Directory.Exists(backupsRoot))
        {
            return new BackupCleanupResult
            {
                Success = true,
                DeletedCount = 0,
                FreedBytes = 0,
                ErrorCode = "BACKUP_DIR_MISSING",
            };
        }

        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-retentionDays);
        long freedBytes = 0;
        int deletedCount = 0;
        int failedCount = 0;

        lock (_backupLock)
        {
            List<string> expiredBaks;
            try
            {
                expiredBaks = Directory
                    .EnumerateFiles(backupsRoot, "*.bak", SearchOption.AllDirectories)
                    .Where(f => ReadLastWriteTimeUtc(f) < cutoffUtc)
                    .ToList();
            }
            catch (Exception ex)
            {
                HaloLogger.App.Error("CleanupOlderThan: enumerate backups failed", ex);
                return new BackupCleanupResult
                {
                    Success = false,
                    ErrorCode = "BACKUP_DELETE_FAILED",
                };
            }

            // 受影响的 session 目录集合：删除主体后需重建索引
            var affectedSessionDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var removedBySession = new Dictionary<string, HashSet<string>>(
                StringComparer.OrdinalIgnoreCase
            );

            foreach (string bak in expiredBaks)
            {
                if (ct.IsCancellationRequested)
                {
                    return CancelledCleanup(freedBytes, deletedCount, failedCount);
                }

                string? sessionDir = Path.GetDirectoryName(bak);
                (long freed, int deleted, int failed) = DeleteFile(bak, isBackupBody: true);
                freedBytes += freed;
                deletedCount += deleted;
                failedCount += failed;

                // meta 跟随主体删除，不计入 DeletedCount
                string meta = bak + ".meta.json";
                if (File.Exists(meta))
                {
                    (long metaFreed, _, int metaFailed) = DeleteFile(meta, isBackupBody: false);
                    freedBytes += metaFreed;
                    failedCount += metaFailed;
                }

                if (deleted > 0 && !string.IsNullOrEmpty(sessionDir))
                {
                    affectedSessionDirs.Add(sessionDir);
                    if (!removedBySession.TryGetValue(sessionDir, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        removedBySession[sessionDir] = set;
                    }
                    set.Add(bak);
                }
            }

            // 重建受影响会话的索引（复用现有方法，保留未过期条目）
            foreach (var kv in removedBySession)
            {
                RebuildIndexAfterPrune(kv.Key, kv.Value);
            }

            // 自底向上清理空目录（删空即删，保留 backups 根骨架）
            PruneEmptyDirectories(backupsRoot, ct);
        }

        HaloLogger.App.Info(
            $"[Backup] cleanup scope=expired days={retentionDays} deleted={deletedCount} failed={failedCount} freedBytes={freedBytes}"
        );
        return BuildResult(freedBytes, deletedCount, failedCount);
    }

    private static BackupCleanupResult BuildResult(
        long freedBytes,
        int deletedCount,
        int failedCount
    )
    {
        if (failedCount > 0)
        {
            return new BackupCleanupResult
            {
                Success = true,
                FreedBytes = freedBytes,
                DeletedCount = deletedCount,
                FailedCount = failedCount,
                Warning = $"部分备份被占用未删除（{failedCount} 个），可稍后重试",
            };
        }

        return new BackupCleanupResult
        {
            Success = true,
            FreedBytes = freedBytes,
            DeletedCount = deletedCount,
            FailedCount = 0,
        };
    }

    private static BackupCleanupResult CancelledCleanup(
        long freedBytes,
        int deletedCount,
        int failedCount
    )
    {
        return new BackupCleanupResult
        {
            Success = false,
            ErrorCode = "DELETE_CANCELLED",
            FreedBytes = freedBytes,
            DeletedCount = deletedCount,
            FailedCount = failedCount,
        };
    }

    /// <summary>递归删除一个目录（workspace 层），累计释放字节与删除/失败计数；单文件失败跳过不整体失败。</summary>
    private static (long Freed, int Deleted, int Failed) DeleteTree(
        string dir,
        CancellationToken ct
    )
    {
        long freed = 0;
        int deleted = 0;
        int failed = 0;

        string[] files;
        try
        {
            // bak/meta/index 在 workspace/session 两层之下，必须递归枚举才能逐个计数。
            files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"[Backup] enumerate '{dir}' failed: {ex.GetType().Name}");
            failed++;
            return (freed, deleted, failed);
        }

        foreach (string file in files)
        {
            if (ct.IsCancellationRequested)
            {
                // 取消时不整树删除，已删文件不回滚；剩余交给下次清理。
                return (freed, deleted, failed);
            }

            bool isBody = file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);
            (long f, int d, int fl) = DeleteFile(file, isBody);
            freed += f;
            deleted += d;
            failed += fl;
        }

        // 文件已逐个删除，此处仅清掉空目录骨架；删除失败（占用/竞态）记入失败数。
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"[Backup] delete dir '{dir}' failed: {ex.GetType().Name}");
            failed++;
        }

        return (freed, deleted, failed);
    }

    /// <summary>删除单个文件，累计释放字节；isBackupBody 决定是否计入 DeletedCount。失败记 FailedCount 并告警（不写堆栈）。</summary>
    private static (long Freed, int Deleted, int Failed) DeleteFile(string file, bool isBackupBody)
    {
        long length = 0;
        try
        {
            var info = new FileInfo(file);
            if (info.Exists)
            {
                length = info.Length;
            }
        }
        catch
        {
            // 读取长度失败按 0 计，删除仍可尝试
        }

        try
        {
            File.Delete(file);
            return (length, isBackupBody ? 1 : 0, 0);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"[Backup] delete '{file}' failed: {ex.GetType().Name}");
            return (0, 0, 1);
        }
    }

    private static DateTime ReadLastWriteTimeUtc(string file)
    {
        try
        {
            return File.GetLastWriteTimeUtc(file);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>自底向上删除空的 session/workspace 目录，保留 backups 根骨架。</summary>
    private static void PruneEmptyDirectories(string backupsRoot, CancellationToken ct)
    {
        try
        {
            string[] sessionDirs = Directory.GetDirectories(
                backupsRoot,
                "*",
                SearchOption.AllDirectories
            );
            Array.Sort(sessionDirs, (a, b) => b.Length.CompareTo(a.Length));
            foreach (string dir in sessionDirs)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch
                {
                    // 非空或删除失败保留，下次清理再处理
                }
            }
        }
        catch
        {
            // 枚举失败不影响主体清理结果
        }
    }
}
