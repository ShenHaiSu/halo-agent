using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Infrastructure.Storage;

internal static partial class FileBackupVault
{
    /// <summary>执行一次清理；返回报告与「按会话目录分组的已删文件名」，供调用方重建索引。</summary>
    internal static FileBackupSweepResult Sweep(
        string dataRoot,
        FileBackupCleanupScope scope,
        int retentionDays,
        bool dryRun,
        IReadOnlySet<string> liveWorkspaceIds,
        IReadOnlySet<string> liveSessionKeys,
        CancellationToken ct
    )
    {
        var warnings = new List<string>();
        var deletedBySession = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );

        string root = Root(dataRoot);
        if (!Directory.Exists(root))
        {
            return new FileBackupSweepResult
            {
                Report = BaseReport(scope, retentionDays, dryRun),
                DeletedBySessionDir = deletedBySession,
            };
        }

        DateTime cutoff = DateTime.UtcNow - TimeSpan.FromDays(Math.Max(0, retentionDays));
        bool includeExpired =
            scope == FileBackupCleanupScope.Expired
            || scope == FileBackupCleanupScope.ExpiredAndOrphan;
        bool includeOrphan =
            scope == FileBackupCleanupScope.Orphan
            || scope == FileBackupCleanupScope.ExpiredAndOrphan;

        var acc = new SweepAccumulator();
        foreach (FileBackupSessionDir entry in EnumerateSessionDirs(dataRoot))
        {
            ct.ThrowIfCancellationRequested();
            bool isOrphan = IsOrphan(entry, liveWorkspaceIds, liveSessionKeys);

            // 孤儿优先于过期：整目录删除，不再逐文件判过期（避免重复计数）。
            if (includeOrphan && isOrphan)
            {
                SweepOrphanDir(dataRoot, entry, dryRun, ct, acc, deletedBySession, warnings);
                continue;
            }

            if (!includeExpired)
                continue;

            SweepExpiredFiles(entry, cutoff, dryRun, ct, acc, deletedBySession, warnings);
        }

        var report = new FileBackupCleanupReport
        {
            DryRun = dryRun,
            Scope = scope,
            RetentionDays = scope == FileBackupCleanupScope.Orphan ? 0 : retentionDays,
            ScannedFiles = acc.ScannedFiles,
            ScannedBytes = acc.ScannedBytes,
            MatchedFiles = acc.MatchedFiles,
            MatchedBytes = acc.MatchedBytes,
            DeletedFiles = acc.DeletedFiles,
            FreedBytes = acc.FreedBytes,
            FailedEntries = acc.FailedEntries,
            RemovedOrphanDirs = acc.RemovedOrphanDirs,
            RemovedEmptyDirs = acc.RemovedEmptyDirs,
            Warnings = warnings,
        };
        return new FileBackupSweepResult
        {
            Report = report,
            DeletedBySessionDir = deletedBySession,
        };
    }

    /// <summary>单目录特化：按 mtime 保留 keep 个 .bak，与全局 Sweep 共用删除内核。</summary>
    internal static FileBackupSweepResult SweepSession(
        string sessionDir,
        int keep,
        bool dryRun,
        CancellationToken ct = default
    )
    {
        var emptyMap = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        if (keep < 0)
            keep = 0;
        if (!Directory.Exists(sessionDir))
            return new FileBackupSweepResult
            {
                Report = new FileBackupCleanupReport
                {
                    DryRun = dryRun,
                    Scope = FileBackupCleanupScope.Expired,
                },
                DeletedBySessionDir = emptyMap,
            };

        string[] baks = EnumerateBakFiles(sessionDir).ToArray();
        long scanned = baks.Sum(SafeLength);
        if (baks.Length <= keep)
        {
            return new FileBackupSweepResult
            {
                Report = new FileBackupCleanupReport
                {
                    DryRun = dryRun,
                    Scope = FileBackupCleanupScope.Expired,
                    ScannedFiles = baks.Length,
                    ScannedBytes = scanned,
                },
                DeletedBySessionDir = emptyMap,
            };
        }

        Array.Sort(
            baks,
            (a, b) =>
            {
                int c = SafeWriteTime(a).CompareTo(SafeWriteTime(b));
                return c != 0 ? c : string.Compare(a, b, StringComparison.Ordinal);
            }
        );

        int remove = baks.Length - keep;
        var deleted = new List<string>();
        long matched = 0;
        long freed = 0;
        int matchedCount = 0;
        for (int i = 0; i < remove; i++)
        {
            ct.ThrowIfCancellationRequested();
            long len = SafeLength(baks[i]);
            matched += len;
            matchedCount++;
            if (dryRun)
                continue;
            try
            {
                File.Delete(baks[i]);
                freed += len;
                deleted.Add(Path.GetFileName(baks[i]));
                TryDeleteMeta(baks[i]);
            }
            catch
            {
                // 单文件失败跳过，保持尽力而为
            }
        }

        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (deleted.Count > 0)
            map[sessionDir] = deleted;
        return new FileBackupSweepResult
        {
            Report = new FileBackupCleanupReport
            {
                DryRun = dryRun,
                Scope = FileBackupCleanupScope.Expired,
                ScannedFiles = baks.Length,
                ScannedBytes = scanned,
                MatchedFiles = matchedCount,
                MatchedBytes = matched,
                DeletedFiles = deleted.Count,
                FreedBytes = freed,
            },
            DeletedBySessionDir = map,
        };
    }

    /// <summary>为配额腾挪空间：先压每会话超额，再清孤儿。返回实际释放字节，并回传已删文件名供重建索引。</summary>
    internal static long ReclaimForQuota(
        string dataRoot,
        int keepPerSession,
        IReadOnlySet<string>? liveWorkspaceIds,
        IReadOnlySet<string>? liveSessionKeys,
        out IReadOnlyDictionary<string, IReadOnlyList<string>> deletedBySessionDir
    )
    {
        long freed = 0;
        var deleted = new Dictionary<string, IReadOnlyList<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (FileBackupSessionDir entry in EnumerateSessionDirs(dataRoot))
        {
            bool isOrphan =
                liveWorkspaceIds != null
                && liveSessionKeys != null
                && IsOrphan(entry, liveWorkspaceIds, liveSessionKeys);
            if (isOrphan)
            {
                long before = SumBakBytes(entry.Directory);
                if (
                    DeleteSessionDir(
                        dataRoot,
                        entry.WorkspaceId,
                        entry.SessionId,
                        CancellationToken.None,
                        out _
                    )
                )
                {
                    freed += before;
                    deleted[entry.Directory] = EnumerateBakNames(entry.Directory).ToList();
                }
            }
            else
            {
                var result = SweepSession(entry.Directory, keepPerSession, dryRun: false);
                freed += result.Report.FreedBytes;
                foreach (var (dir, names) in result.DeletedBySessionDir)
                    deleted[dir] = names;
            }
        }
        deletedBySessionDir = deleted;
        return freed;
    }

    private static FileBackupCleanupReport BaseReport(
        FileBackupCleanupScope scope,
        int retentionDays,
        bool dryRun
    ) =>
        new()
        {
            DryRun = dryRun,
            Scope = scope,
            RetentionDays = scope == FileBackupCleanupScope.Orphan ? 0 : retentionDays,
        };

    private static void SweepOrphanDir(
        string dataRoot,
        FileBackupSessionDir entry,
        bool dryRun,
        CancellationToken ct,
        SweepAccumulator acc,
        IDictionary<string, IReadOnlyList<string>> deletedBySession,
        List<string> warnings
    )
    {
        long dirBytes = SumBakBytes(entry.Directory);
        int dirCount = CountBak(entry.Directory);
        acc.ScannedFiles += dirCount;
        acc.ScannedBytes += dirBytes;
        acc.MatchedFiles += dirCount;
        acc.MatchedBytes += dirBytes;
        if (dryRun)
            return;

        if (DeleteSessionDir(dataRoot, entry.WorkspaceId, entry.SessionId, ct, out var failures))
        {
            acc.DeletedFiles += dirCount;
            acc.FreedBytes += dirBytes;
            acc.RemovedOrphanDirs++;
            deletedBySession[entry.Directory] = EnumerateBakNames(entry.Directory).ToList();
        }
        else
        {
            acc.FailedEntries += Math.Max(1, failures.Count);
            warnings.Add(
                $"DELETE_FAILED workspaceId={entry.WorkspaceId} sessionId={entry.SessionId}"
            );
        }
    }

    private static void SweepExpiredFiles(
        FileBackupSessionDir entry,
        DateTime cutoff,
        bool dryRun,
        CancellationToken ct,
        SweepAccumulator acc,
        IDictionary<string, IReadOnlyList<string>> deletedBySession,
        List<string> warnings
    )
    {
        foreach (string bak in EnumerateBakFiles(entry.Directory))
        {
            ct.ThrowIfCancellationRequested();
            long len = SafeLength(bak);
            acc.ScannedFiles++;
            acc.ScannedBytes += len;
            if (SafeWriteTime(bak) >= cutoff)
                continue;

            acc.MatchedFiles++;
            acc.MatchedBytes += len;
            if (dryRun)
                continue;
            try
            {
                File.Delete(bak);
                acc.DeletedFiles++;
                acc.FreedBytes += len;
                AddDeleted(deletedBySession, entry.Directory, Path.GetFileName(bak));
                TryDeleteMeta(bak);
            }
            catch
            {
                acc.FailedEntries++;
                warnings.Add($"DELETE_FAILED {Path.GetFileName(bak)}");
            }
        }

        if (
            !dryRun
            && deletedBySession.TryGetValue(entry.Directory, out var removed)
            && removed.Count > 0
            && TryRecycleEmptyDirs(Root(entry.Directory), entry, out int recycled)
        )
        {
            acc.RemovedEmptyDirs += recycled;
        }
    }

    private sealed class SweepAccumulator
    {
        public int ScannedFiles;
        public long ScannedBytes;
        public int MatchedFiles;
        public long MatchedBytes;
        public int DeletedFiles;
        public long FreedBytes;
        public int FailedEntries;
        public int RemovedOrphanDirs;
        public int RemovedEmptyDirs;
    }
}
