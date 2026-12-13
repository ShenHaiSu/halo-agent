namespace Host.Desktop.Plugins;

/// <summary>安装前预检结论：可安装性 + 需要用户确认的风险项。</summary>
public sealed record PluginInstallPlan(
    string Id,
    string Name,
    string Version,
    string Kind,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> CapabilityKinds,
    IReadOnlyList<string> Commands,
    List<string> Warnings,
    bool RequiresConfirmation
);

/// <summary>
/// 安装前预检：把「这个包要什么权限、跑什么命令、缺什么运行时」摊开给用户确认。
/// 只做判定与文案，不触碰磁盘写入（解包交 <see cref="PluginPackage"/>）。
/// </summary>
public static class PluginInstallPlanner
{
    /// <summary>命令首 token 白名单外的可执行文件视为高风险，需要用户显式确认。</summary>
    private static readonly string[] TrustedFirstTokens =
    {
        "python",
        "py",
        "python3",
        "node",
        "cmd",
        "echo",
    };

    public static PluginInstallPlan Build(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var commands = CollectCommands(manifest);
        var warnings = new List<string>();

        if (manifest.Kind.Equals("sandboxed", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("该插件运行在独立子进程，宿主仅通过回环通道代理其能力。");
        }

        foreach (string permission in manifest.Permissions)
        {
            warnings.Add(DescribePermission(permission));
        }

        foreach (string command in commands)
        {
            string firstToken = FirstToken(command).ToLowerInvariant();
            if (!TrustedFirstTokens.Contains(firstToken, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"命令首 token '{firstToken}' 不在常见解释器白名单内，请确认来源可信：{command}");
            }
        }

        if (manifest.Capabilities.Ui.Count > 0)
        {
            warnings.Add("该插件声明界面组件，启用后可在详情弹窗的插件面板槽位渲染。");
        }

        var kinds = new List<string>();
        if (manifest.Capabilities.Tools.Count > 0)
        {
            kinds.Add("tools");
        }

        if (manifest.Capabilities.BridgeMethods.Count > 0)
        {
            kinds.Add("bridgeMethods");
        }

        if (manifest.Capabilities.Ui.Count > 0)
        {
            kinds.Add("ui");
        }

        return new PluginInstallPlan(
            manifest.Id,
            manifest.Name,
            manifest.Version,
            manifest.Kind,
            manifest.Permissions,
            kinds,
            commands,
            warnings,
            warnings.Count > 0
        );
    }

    private static List<string> CollectCommands(PluginManifest manifest) =>
        manifest
            .Capabilities.Tools.Select(t => t.Command)
            .Concat(manifest.Capabilities.BridgeMethods.Select(m => m.Command))
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static string DescribePermission(string permission) =>
        permission switch
        {
            "workspace.read" => "该插件可读取工作区文件。",
            "workspace.write" => "该插件可写入工作区文件。",
            "network.outbound" => "该插件可发起出站网络请求。",
            "secret.use" => "该插件可使用你已配置的凭据（前端仅见掩码）。",
            "ui.render" => "该插件可渲染界面组件。",
            _ => $"该插件声明了未登记权限 '{permission}'，请确认来源可信。",
        };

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
}
