using System.Text.Json;

namespace Host.Desktop.Mcp;

/// <summary>
/// 工具级确认规则：按工具名/语义（写操作关键词、路径参数）判断是否需要调用前确认。
/// 与配置级 requireConfirm 互补（分册 10 §2）。判断「尽力而为」，宁可多确认不可漏确认。
/// </summary>
public static class ConfirmPolicy
{
    // 破坏性不可逆操作：命中工具名即要求确认。
    private static readonly string[] DangerVerbs =
    {
        "delete",
        "remove",
        "drop",
        "truncate",
        "format",
        "kill",
        "exec",
        "run",
        "shell",
        "command",
        "deploy",
        "publish",
    };

    // 一般写操作语义：命中工具名且参数含路径/目标键非空才要求确认。
    private static readonly string[] WriteVerbs =
    {
        "write",
        "create",
        "delete",
        "remove",
        "update",
        "edit",
        "modify",
        "patch",
        "put",
        "post",
        "append",
        "move",
        "rename",
        "mkdir",
        "rmdir",
        "chmod",
        "chown",
        "truncate",
        "format",
        "install",
        "uninstall",
        "publish",
        "deploy",
        "drop",
        "alter",
        "insert",
        "grant",
        "revoke",
        "kill",
        "exec",
        "run",
        "shell",
        "command",
    };

    // 中文写操作语义关键词。
    private static readonly string[] WriteVerbsCn =
    {
        "写入",
        "创建",
        "删除",
        "修改",
        "更新",
        "移动",
        "重命名",
        "安装",
        "卸载",
        "发布",
        "部署",
        "执行",
    };

    // 路径/目标类参数键：调用前确认与远端路径复核共用同一份表。
    internal static readonly string[] PathKeys =
    {
        "file_path",
        "path",
        "dir",
        "directory",
        "target_path",
        "file",
        "uri",
        "destination",
        "dest",
        "target",
    };

    /// <summary>工具是否需要调用前确认（配置级 requireConfirm 由 Adapter 单独判断）。</summary>
    public static bool Matches(string? remoteName, JsonElement arguments)
    {
        string name = (remoteName ?? string.Empty).ToLowerInvariant();
        if (McpConfirmV2.IsEnabled)
        {
            if (ContainsAny(name, DangerVerbs))
            {
                return true;
            }

            return (ContainsAny(name, WriteVerbs) || ContainsAny(name, WriteVerbsCn))
                && HasPathArgument(arguments);
        }

        foreach (var verb in WriteVerbs)
        {
            if (name.Contains(verb, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (var verb in WriteVerbsCn)
        {
            if (name.Contains(verb, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return HasPathArgument(arguments);
    }

    private static bool ContainsAny(string name, string[] verbs)
    {
        foreach (var verb in verbs)
        {
            if (name.Contains(verb, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPathArgument(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in arguments.EnumerateObject())
        {
            if (
                PathKeys.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(prop.Value.GetString())
            )
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 调用前确认的收紧开关：默认关闭；开启后无法挂起确认时直接拒绝、不再放行。
/// 开关值取自环境变量，进程内只读一次并缓存；单测可用覆盖值临时指定。
/// </summary>
internal static class McpConfirmV2
{
    internal const string SwitchName = "MCP_CONFIRM_V2";

    private static readonly bool CachedValue = ReadFromEnvironment();

    /// <summary>单测覆盖值：为空时走环境变量缓存，用完需置空还原。</summary>
    internal static bool? TestOverride { get; set; }

    internal static bool IsEnabled => TestOverride ?? CachedValue;

    private static bool ReadFromEnvironment()
    {
        string raw = (Environment.GetEnvironmentVariable(SwitchName) ?? string.Empty).Trim();
        return raw.Equals("1", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 确认门流程封装：把「登记 pending → 推送弹窗 → 阻塞等待」收敛为一次调用，
/// 供 <see cref="McpToolAdapter"/> 在 CallToolAsync 之前使用。
/// </summary>
public static class ConfirmGateFlow
{
    /// <summary>
    /// 发起并等待一次确认。缺少会话上下文或已有待确认项时返回 <see cref="ConfirmOutcome.Unavailable"/>。
    /// </summary>
    public static async Task<ConfirmOutcome> AwaitAsync(
        string? sessionId,
        string serverName,
        string remoteName,
        CancellationToken sessionCt,
        CancellationToken callCt
    )
    {
        string sid = (sessionId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sid))
        {
            return ConfirmOutcome.Unavailable;
        }

        string title = $"确认调用 MCP 工具 '{remoteName}'（server：{serverName}）";
        string detail = $"即将对 MCP server '{serverName}' 执行工具 '{remoteName}'。该操作可能修改外部状态，请确认是否继续。";

        var (created, ticket, _) = ConfirmGate.TryCreate(sid, title, detail);
        if (!created)
        {
            return ConfirmOutcome.Unavailable;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCt, callCt);
        return await ConfirmGate
            .WaitForAsync(sid, ticket, ConfirmGate.DefaultTimeoutSec, linked.Token)
            .ConfigureAwait(false);
    }
}
