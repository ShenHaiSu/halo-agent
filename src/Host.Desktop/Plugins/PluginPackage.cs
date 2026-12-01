using System.IO.Compression;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Plugins;

/// <summary>解包结果：成功给出插件根目录，失败给出可展示原因（不抛异常）。</summary>
public sealed record PluginPackageExtractResult(bool Ok, string? RootDirectory, string? Error)
{
    public static PluginPackageExtractResult Success(string root) => new(true, root, null);

    public static PluginPackageExtractResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// 插件安装包读取：支持「已解压目录」与「zip 包」两种来源，只负责找到并解析清单。
/// 解包落盘见 <see cref="PluginPackageExtractor"/>；两者共享 <see cref="IsArchive"/> 判定。
/// </summary>
public static class PluginPackage
{
    public const string ManifestFileName = "plugin.json";
    public const string ArchiveSuffix = ".zip";
    public const string AltArchiveSuffix = ".haloplugin";

    private static readonly string[] ArchiveSuffixes = { ArchiveSuffix, AltArchiveSuffix };

    /// <summary>是否按压缩包处理（其余按已解压目录处理）。</summary>
    public static bool IsArchive(string sourcePath) =>
        ArchiveSuffixes.Any(s =>
            (sourcePath ?? string.Empty).EndsWith(s, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>读取来源包内的清单；失败返回 null 并给出原因。</summary>
    public static PluginManifest? TryReadManifest(
        string sourcePath,
        out string? error,
        string? hostVersion = null
    )
    {
        error = null;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            error = "安装包路径不能为空。";
            return null;
        }

        try
        {
            if (IsArchive(sourcePath))
            {
                using var archive = ZipFile.OpenRead(sourcePath);
                string? prefix = FindManifestPrefix(archive, out error);
                if (prefix == null)
                {
                    return null;
                }

                var entry = archive.GetEntry(prefix + ManifestFileName);
                if (entry == null)
                {
                    error = $"安装包缺少 {ManifestFileName}。";
                    return null;
                }

                string json;
                using (var stream = entry.Open())
                using (var reader = new StreamReader(stream))
                {
                    json = reader.ReadToEnd();
                }

                return ParseManifest(json, hostVersion, out error);
            }

            string manifestPath = Path.Combine(sourcePath, ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                error = $"目录缺少 {ManifestFileName}。";
                return null;
            }

            return ParseManifest(File.ReadAllText(manifestPath), hostVersion, out error);
        }
        catch (Exception ex)
        {
            error = $"读取安装包失败：{HaloLogger.MaskSensitiveText(ex.Message)}";
            return null;
        }
    }

    /// <summary>把来源包解包到目标目录（已存在则先清空），返回插件根目录。</summary>
    public static PluginPackageExtractResult ExtractTo(string sourcePath, string targetDirectory) =>
        PluginPackageExtractor.ExtractTo(sourcePath, targetDirectory);

    private static PluginManifest? ParseManifest(
        string json,
        string? hostVersion,
        out string? error
    )
    {
        return PluginManifestParser.TryParse(json, out var manifest, out error, hostVersion)
            ? manifest
            : null;
    }

    /// <summary>定位清单所在层级：包根优先，其次唯一顶层目录（解包时剥离一层）。</summary>
    private static string? FindManifestPrefix(ZipArchive archive, out string? error)
    {
        error = null;
        var entries = archive.Entries.Where(e => !string.IsNullOrWhiteSpace(e.FullName)).ToList();
        if (entries.Count == 0)
        {
            error = "安装包为空。";
            return null;
        }

        if (entries.Any(e => e.FullName.Replace('\\', '/') == ManifestFileName))
        {
            return string.Empty;
        }

        var topLevel = entries
            .Select(e => e.FullName.Replace('\\', '/').Split('/')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (topLevel.Count == 1 && topLevel[0] != ManifestFileName)
        {
            string candidate = topLevel[0] + "/" + ManifestFileName;
            if (entries.Any(e => e.FullName.Replace('\\', '/') == candidate))
            {
                return topLevel[0] + "/";
            }
        }

        error = $"安装包根目录与唯一子目录下均未找到 {ManifestFileName}。";
        return null;
    }

    /// <summary>供解包器复用同一清单定位逻辑（避免两处实现漂移）。</summary>
    internal static string? FindPrefix(ZipArchive archive, out string? error) =>
        FindManifestPrefix(archive, out error);
}
