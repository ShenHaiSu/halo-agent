using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Infrastructure.Storage;

/// <summary>
/// 文件备份目录的文件系统原语：枚举、度量、删除、空目录回收。无仓储依赖。
/// 路径安全复用 <see cref="SessionDirectoryDeletion"/>，目录删除复用 <see cref="SafeDirectoryDelete"/>。
/// </summary>
internal static partial class FileBackupVault
{
    /// <summary>backups 根目录（不保证存在）。</summary>
    internal static string Root(string dataRoot) =>
        Path.Combine(
            string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot,
            "backups"
        );

    /// <summary>解析 &lt;DataRoot&gt;/backups/&lt;ws&gt;/&lt;sess&gt;；ws/sess 非法时返回 false（防穿越）。</summary>
    internal static bool TryResolveSessionDir(
        string dataRoot,
        string workspaceId,
        string sessionId,
        out string directory
    )
    {
        directory = string.Empty;
        string root = Root(dataRoot);
        if (!SessionDirectoryDeletion.TryResolveChildDirectory(root, workspaceId, out string wsDir))
            return false;
        return SessionDirectoryDeletion.TryResolveChildDirectory(wsDir, sessionId, out directory);
    }

    /// <summary>枚举全部会话备份目录（一层 ws + 一层 sess）。不存在的层级跳过。</summary>
    internal static IReadOnlyList<FileBackupSessionDir> EnumerateSessionDirs(string dataRoot)
    {
        var result = new List<FileBackupSessionDir>();
        string root = Root(dataRoot);
        if (!Directory.Exists(root))
            return result;

        foreach (string wsDir in SafeEnumerateDirs(root))
        {
            foreach (string sessDir in SafeEnumerateDirs(wsDir))
            {
                result.Add(
                    new FileBackupSessionDir
                    {
                        WorkspaceId = Path.GetFileName(wsDir),
                        SessionId = Path.GetFileName(sessDir),
                        Directory = sessDir,
                    }
                );
            }
        }
        return result;
    }

    /// <summary>度量 backups 根下 .bak 总量（与 GetGlobalBackupBytes 同口径，供配额判定）。</summary>
    internal static long MeasureBytes(string dataRoot)
    {
        try
        {
            string root = Root(dataRoot);
            if (!Directory.Exists(root))
                return 0;

            long total = 0;
            foreach (
                string f in Directory.EnumerateFiles(root, "*.bak", SearchOption.AllDirectories)
            )
            {
                try
                {
                    total += new FileInfo(f).Length;
                }
                catch
                {
                    // 忽略竞态
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>删除单个会话的整个备份目录（级联清理用）；幂等，不存在视为成功。</summary>
    internal static bool DeleteSessionDir(
        string dataRoot,
        string workspaceId,
        string sessionId,
        CancellationToken ct,
        out IReadOnlyList<string> failedPaths
    )
    {
        failedPaths = Array.Empty<string>();
        if (!TryResolveSessionDir(dataRoot, workspaceId, sessionId, out string directory))
        {
            failedPaths = new[] { $"{Root(dataRoot)}\\{workspaceId}\\{sessionId}" };
            return false;
        }
        return DeleteResolvedDirectory(directory, ct, out failedPaths);
    }

    /// <summary>删除整个工作区的备份目录（工作区彻底删除用）；幂等。</summary>
    internal static bool DeleteWorkspaceDir(
        string dataRoot,
        string workspaceId,
        CancellationToken ct,
        out IReadOnlyList<string> failedPaths
    )
    {
        failedPaths = Array.Empty<string>();
        string root = Root(dataRoot);
        return SafeDirectoryDelete.TryDeleteChild(
            root,
            workspaceId,
            recursive: true,
            ct,
            out failedPaths
        );
    }

    private static bool DeleteResolvedDirectory(
        string directory,
        CancellationToken ct,
        out IReadOnlyList<string> failedPaths
    )
    {
        failedPaths = Array.Empty<string>();
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(directory))
                return true;
            if (SafeDirectoryDelete.IsReparsePoint(directory))
            {
                failedPaths = new[] { directory };
                return false;
            }
            Directory.Delete(directory, recursive: true);
            return !Directory.Exists(directory);
        }
        catch
        {
            failedPaths = new[] { directory };
            return false;
        }
    }
}
