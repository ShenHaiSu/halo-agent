using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Host.Desktop.Infrastructure.Storage;

internal static partial class FileBackupVault
{
    private static bool IsOrphan(
        FileBackupSessionDir entry,
        IReadOnlySet<string> liveWorkspaceIds,
        IReadOnlySet<string> liveSessionKeys
    )
    {
        if (!liveWorkspaceIds.Contains(entry.WorkspaceId))
            return true;
        string key = $"{entry.WorkspaceId}|{entry.SessionId}";
        return !liveSessionKeys.Contains(key);
    }

    private static DateTime SafeWriteTime(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static int CountBak(string directory) => EnumerateBakFiles(directory).Count();

    private static long SumBakBytes(string directory) =>
        EnumerateBakFiles(directory).Sum(SafeLength);

    private static IEnumerable<string> EnumerateBakFiles(string directory)
    {
        if (!Directory.Exists(directory))
            return Array.Empty<string>();
        try
        {
            return Directory.GetFiles(directory, "*.bak");
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> EnumerateBakNames(string directory) =>
        EnumerateBakFiles(directory).Select(Path.GetFileName)!;

    private static IEnumerable<string> SafeEnumerateDirs(string parent)
    {
        try
        {
            return Directory.GetDirectories(parent);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static void TryDeleteMeta(string bak)
    {
        try
        {
            string meta = bak + ".meta.json";
            if (File.Exists(meta))
                File.Delete(meta);
        }
        catch
        {
            // meta 删除失败不影响主流程
        }
    }

    private static void AddDeleted(
        IDictionary<string, IReadOnlyList<string>> map,
        string sessionDir,
        string name
    )
    {
        if (!map.TryGetValue(sessionDir, out var list))
            list = Array.Empty<string>();
        map[sessionDir] = list.Append(name).ToList();
    }

    private static bool TryRecycleEmptyDirs(
        string root,
        FileBackupSessionDir entry,
        out int recycled
    )
    {
        recycled = 0;
        try
        {
            if (!Directory.Exists(entry.Directory))
                return true;
            if (Directory.GetFileSystemEntries(entry.Directory).Length > 0)
                return true;
            Directory.Delete(entry.Directory, recursive: false);
            recycled++;

            string wsDir = Path.GetDirectoryName(entry.Directory) ?? string.Empty;
            if (
                !string.IsNullOrEmpty(wsDir)
                && !string.Equals(wsDir, root, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(wsDir)
                && Directory.GetFileSystemEntries(wsDir).Length == 0
            )
            {
                Directory.Delete(wsDir, recursive: false);
                recycled++;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class FileBackupSessionDir
{
    public string WorkspaceId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string Directory { get; init; } = string.Empty;
}
