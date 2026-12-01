using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Plugins;

/// <summary>安装编排结果：成功给出插件 id 与预检摘要，失败给出稳定错误码。</summary>
public sealed record PluginInstallResult(
    bool Ok,
    string? PluginId,
    string? Code,
    string? Message,
    IReadOnlyList<string> Warnings
)
{
    public static PluginInstallResult Success(string id, IReadOnlyList<string> warnings) =>
        new(true, id, null, "已安装，默认停用；启用后其能力才生效。", warnings);

    public static PluginInstallResult Fail(string code, string message) =>
        new(false, null, code, message, Array.Empty<string>());
}

/// <summary>
/// 本地安装编排：校验来源 → 预检（权限/命令/依赖）→ 解包到插件目录 → 刷新发现态。
/// 落盘只经 <see cref="PluginPackage"/> 与 <see cref="PluginLoader"/>，本类不写业务状态。
/// </summary>
public sealed class PluginInstaller
{
    private readonly PluginLoader _loader;
    private readonly string _pluginsDirectory;

    public PluginInstaller(PluginLoader loader, string pluginsDirectory)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _pluginsDirectory = pluginsDirectory ?? string.Empty;
    }

    /// <summary>安装前预检：只读包内清单，不落盘。</summary>
    public PluginInstallPlan? BuildPlan(string sourcePath, out string? error)
    {
        error = null;
        var manifest = PluginPackage.TryReadManifest(sourcePath, out error);
        return manifest == null ? null : PluginInstallPlanner.Build(manifest);
    }

    /// <summary>执行安装：默认停用，不自动启用（启用仍由用户显式触发）。</summary>
    public PluginInstallResult Install(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return PluginInstallResult.Fail("INVALID_ARGS", "安装包路径不能为空。");
        }

        string? readError = null;
        PluginManifest? manifest = PluginPackage.TryReadManifest(sourcePath, out readError);
        if (manifest == null)
        {
            return PluginInstallResult.Fail("PLUGIN_PACKAGE_INVALID", readError ?? "安装包不合法。");
        }

        if (_loader.Get(manifest.Id) != null)
        {
            return PluginInstallResult.Fail(
                "PLUGIN_ALREADY_INSTALLED",
                $"插件 '{manifest.Id}' 已安装，请先卸载再重装。"
            );
        }

        PluginInstallPlan plan = PluginInstallPlanner.Build(manifest);
        CheckRuntimeDependencies(plan, sourcePath);

        string target = Path.Combine(_pluginsDirectory, manifest.Id);
        PluginPackageExtractResult extracted = PluginPackage.ExtractTo(sourcePath, target);
        if (!extracted.Ok)
        {
            return PluginInstallResult.Fail("PLUGIN_PACKAGE_INVALID", extracted.Error ?? "解包失败。");
        }

        _loader.Reload();
        HaloLogger.App.Info(
            $"Plugin installed: id={manifest.Id}, version={manifest.Version}, source={Path.GetFileName(sourcePath)}"
        );
        return PluginInstallResult.Success(manifest.Id, plan.Warnings);
    }

    /// <summary>
    /// 依赖检测：命令首 token 是解释器时探测可用性，缺失则给出与 exec_command 一致的引导文案。
    /// 只影响确认提示，不阻断安装（用户可能稍后配置运行时）。
    /// </summary>
    private void CheckRuntimeDependencies(PluginInstallPlan plan, string sourcePath)
    {
        foreach (string command in plan.Commands)
        {
            string token = FirstToken(command).ToLowerInvariant();
            if (
                token.Equals("python", StringComparison.Ordinal)
                || token.Equals("py", StringComparison.Ordinal)
            )
            {
                if (!Host.Desktop.Tools.Process.PythonAvailabilitySnapshot.Current.Found)
                {
                    plan.Warnings.Add(Host.Desktop.Tools.ToolPolicy.PythonMissingMessage);
                }

                break;
            }

            if (token.Equals("node", StringComparison.Ordinal))
            {
                if (!NodeAvailable())
                {
                    plan.Warnings.Add("未检测到 Node.js 运行时，依赖 node 的插件能力将执行失败；请安装 Node.js 后重启宿主。");
                }

                break;
            }
        }

        _ = sourcePath;
    }

    private static bool NodeAvailable()
    {
        try
        {
            string? node = Host.Desktop.Tools.Process.CommandRunnerProbe.FindOnPath("node.exe");
            return !string.IsNullOrWhiteSpace(node);
        }
        catch
        {
            return false;
        }
    }

    private static string FirstToken(string command)
    {
        string trimmed = command.TrimStart();
        if (trimmed.StartsWith('"'))
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 0 ? trimmed[1..end] : trimmed.Trim('"');
        }

        int space = trimmed.IndexOfAny(new[] { ' ', '\t' });
        string token = space > 0 ? trimmed[..space] : trimmed;
        try
        {
            return Path.GetFileName(token);
        }
        catch
        {
            return token;
        }
    }

    /// <summary>供桥层序列化预检结论（camelCase DTO 单一来源）。</summary>
    public static PluginInstallPlanDto ToDto(PluginInstallPlan plan) =>
        new(
            plan.Id,
            plan.Name,
            plan.Version,
            plan.Kind,
            plan.Permissions,
            plan.CapabilityKinds,
            plan.Commands,
            plan.Warnings,
            plan.RequiresConfirmation
        );

    /// <summary>来源包信息展示（文件名 + 是否压缩包）。</summary>
    public static string DescribeSource(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return "(未知来源)";
        }

        string suffix = PluginPackage.IsArchive(sourcePath) ? " (压缩包)" : " (目录)";
        return Path.GetFileName(sourcePath) + suffix;
    }
}

/// <summary>安装预检 DTO（前端确认弹窗数据源，camelCase）。</summary>
public sealed record PluginInstallPlanDto(
    string Id,
    string Name,
    string Version,
    string Kind,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> CapabilityKinds,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> Warnings,
    bool RequiresConfirmation
);
