using System.IO.Compression;

namespace Host.Desktop.Plugins;

/// <summary>
/// 插件安装包解包：把 zip 或已解压目录复制到插件目录下。
/// 安全边界（失败一律降级为错误串，不抛到调用方）：
/// 1) 拒绝路径穿越：条目名含 ..、绝对路径、盘符一律拒绝整包；
/// 2) 条目数与解压总大小设上限，防压缩炸弹占满磁盘；
/// 3) 清单位于包根或唯一顶层目录时，自动剥离该顶层目录。
/// </summary>
public static class PluginPackageExtractor
{
    public const int MaxEntryCount = 2000;
    public const long MaxTotalBytes = 64L * 1024 * 1024;

    public static PluginPackageExtractResult ExtractTo(string sourcePath, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return PluginPackageExtractResult.Fail("目标目录不能为空。");
        }

        try
        {
            string fullTarget = Path.GetFullPath(targetDirectory);
            ResetDirectory(fullTarget);

            if (!PluginPackage.IsArchive(sourcePath))
            {
                CopyDirectory(sourcePath, fullTarget);
                return PluginPackageExtractResult.Success(fullTarget);
            }

            using var archive = ZipFile.OpenRead(sourcePath);
            string? prefix = PluginPackage.FindPrefix(archive, out string? error);
            if (prefix == null)
            {
                return PluginPackageExtractResult.Fail(error ?? "安装包结构不合法。");
            }

            return ExtractEntries(archive, prefix, fullTarget);
        }
        catch (Exception ex)
        {
            return PluginPackageExtractResult.Fail(
                $"解包失败：{Host.Desktop.Infrastructure.Logging.HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
    }

    private static void ResetDirectory(string fullTarget)
    {
        if (Directory.Exists(fullTarget))
        {
            Directory.Delete(fullTarget, recursive: true);
        }

        Directory.CreateDirectory(fullTarget);
    }

    private static PluginPackageExtractResult ExtractEntries(
        ZipArchive archive,
        string prefix,
        string fullTarget
    )
    {
        int count = 0;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            string relative = entry.FullName.Replace('\\', '/');
            bool isDirectory = relative.EndsWith("/", StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(relative) || isDirectory)
            {
                continue;
            }

            if (
                prefix.Length > 0
                && !relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }

            string local = relative[prefix.Length..];
            if (!IsSafeEntryName(local, out string? reason))
            {
                return PluginPackageExtractResult.Fail(reason!);
            }

            count++;
            if (count > MaxEntryCount)
            {
                return PluginPackageExtractResult.Fail($"安装包条目数超过 {MaxEntryCount} 上限。");
            }

            total += entry.Length;
            if (total > MaxTotalBytes)
            {
                return PluginPackageExtractResult.Fail(
                    $"安装包解压后超过 {MaxTotalBytes / 1024 / 1024} MB 上限。"
                );
            }

            string destination = Path.GetFullPath(Path.Combine(fullTarget, local));
            if (!destination.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                return PluginPackageExtractResult.Fail("安装包包含越界路径，已拒绝。");
            }

            string? directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var stream = entry.Open();
            using var file = File.Create(destination);
            stream.CopyTo(file);
        }

        return PluginPackageExtractResult.Success(fullTarget);
    }

    /// <summary>条目名安全校验：拒绝 ..、绝对路径、盘符。</summary>
    private static bool IsSafeEntryName(string entryName, out string? error)
    {
        error = null;
        if (
            string.IsNullOrWhiteSpace(entryName)
            || entryName.Contains("..", StringComparison.Ordinal)
        )
        {
            error = "安装包包含路径穿越条目，已拒绝。";
            return false;
        }

        if (entryName.StartsWith('/') || entryName.StartsWith('\\') || entryName.Contains(':'))
        {
            error = "安装包包含绝对路径条目，已拒绝。";
            return false;
        }

        return true;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            string target = Path.Combine(destination, Path.GetFileName(file));
            File.Copy(file, target, overwrite: true);
        }

        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}
