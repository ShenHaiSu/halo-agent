using System.Text.Json;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Mcp;

/// <summary>
/// 发现式元工具（Direct 暴露）：让模型先「问路」再办事。
/// 不带 serverId 时列出所有已连接 server 及其工具数概览；
/// 带 serverId 时列出该 server 已映射工具的外部名 / 远端名 / 描述。
/// 真正的工具调用仍走 Hidden 的 mcp_&lt;server&gt;_&lt;tool&gt;，避免一次性把几十个工具塞进声明挤占 token。
/// </summary>
public sealed class McpDiscoverTool : IToolHandler
{
    private readonly Func<IReadOnlyList<McpServerListItemDto>> _listServers;
    private readonly Func<string, IReadOnlyList<McpToolViewDto>> _listTools;

    public McpDiscoverTool(
        Func<IReadOnlyList<McpServerListItemDto>> listServers,
        Func<string, IReadOnlyList<McpToolViewDto>> listTools
    )
    {
        _listServers = listServers ?? throw new ArgumentNullException(nameof(listServers));
        _listTools = listTools ?? throw new ArgumentNullException(nameof(listTools));
    }

    public string Name => ToolName;

    public const string ToolName = "mcp_discover";

    public string Description =>
        "Discover tools exposed by connected MCP servers. Call this first to see what MCP tools are available. "
        + "Without serverId: lists every connected server with its tool count. "
        + "With serverId: lists that server's tools (externalName, remoteName, description). "
        + "These tools are Hidden (not in the declaration); invoke by externalName exactly as listed, "
        + "without adding or stripping prefixes.";

    public ToolDefinition GetDefinition() =>
        new(
            Name,
            Description,
            new ToolSchemaBuilder()
                .AddString(
                    "serverId",
                    "Optional. Restrict discovery to one MCP server id. Omit to list all connected servers."
                )
                .Build()
        )
        {
            Exposure = ToolExposure.Direct,
            Category = "mcp",
            PromptBrief = "List available MCP tools before calling them",
        };

    public Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    )
    {
        string? serverId = null;
        try
        {
            if (
                !string.IsNullOrWhiteSpace(call?.ArgumentsJson)
                && JsonDocument
                    .Parse(call!.ArgumentsJson)
                    .RootElement.TryGetProperty("serverId", out var sidEl)
                && sidEl.ValueKind == JsonValueKind.String
            )
            {
                serverId = sidEl.GetString();
            }
        }
        catch (JsonException)
        {
            serverId = null;
        }

        if (string.IsNullOrWhiteSpace(serverId))
        {
            var servers = _listServers();
            if (servers.Count == 0)
            {
                return Task.FromResult(
                    ToolResult.Ok(
                        "No MCP servers are connected. Add one in Settings → MCP 服务器, then retry."
                    )
                );
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Connected MCP servers:");
            foreach (var s in servers)
            {
                sb.AppendLine(
                    $"- {s.Id} ({s.Name}) [{s.Status}] tools={s.ToolCount}"
                        + (string.IsNullOrEmpty(s.ErrorMessage) ? "" : $" error={s.ErrorMessage}")
                );
            }

            sb.AppendLine(
                "These tools are Hidden (not in the declaration). Call mcp_discover with serverId to list a server's tools, "
                    + "then invoke by full externalName exactly as listed, without adding or stripping prefixes."
            );
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }

        var tools = _listTools(serverId);
        if (tools.Count == 0)
        {
            return Task.FromResult(
                ToolResult.Ok(
                    $"MCP server '{serverId}' has no mapped tools (not connected or still loading)."
                )
            );
        }

        var body = new System.Text.StringBuilder();
        body.AppendLine(
            $"Tools for MCP server '{serverId}' (all Hidden; invoke by full externalName exactly as listed):"
        );
        foreach (var t in tools)
        {
            body.AppendLine(
                $"- {t.ExternalName} [Hidden] (remote: {t.RemoteName}): {t.Description}"
            );
        }
        body.AppendLine(
            "Call the tool by its full externalName (e.g. mcp_fs_read_file). Do not strip the mcp_<server>_ prefix and do not call by remote name alone."
        );

        return Task.FromResult(ToolResult.Ok(body.ToString()));
    }
}
