using System.Text;
using System.Text.Json;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Mcp;

/// <summary>
/// 发现式元工具（Direct 暴露）：让模型先「问路」再办事。
/// 不带 serverId 时列出所有已连接 server 及其工具数概览；
/// 带 serverId 时列出该 server 已映射工具的外部名 / 远端名 / 描述 / 参数摘要。
/// 真正的工具调用仍走 Hidden 的 mcp_&lt;server&gt;_&lt;tool&gt;，避免一次性把几十个工具塞进声明挤占 token。
/// 每次按 serverId 列出后触发发现回调，调用方据此把本批工具记为已发现（次轮放行完整声明）。
/// </summary>
public sealed class McpDiscoverTool : IToolHandler
{
    private const int MaxToolLineChars = 300;
    private const int MaxOutputChars = 8000;
    private const int TailReserveChars = 400;
    private const int MaxPropsPerTool = 10;

    private readonly Func<IReadOnlyList<McpServerListItemDto>> _listServers;
    private readonly Func<string, IReadOnlyList<McpToolViewDto>> _listTools;
    private readonly Action<IEnumerable<string>>? _onDiscovered;

    public McpDiscoverTool(
        Func<IReadOnlyList<McpServerListItemDto>> listServers,
        Func<string, IReadOnlyList<McpToolViewDto>> listTools,
        Action<IEnumerable<string>>? onDiscovered = null
    )
    {
        _listServers = listServers ?? throw new ArgumentNullException(nameof(listServers));
        _listTools = listTools ?? throw new ArgumentNullException(nameof(listTools));
        _onDiscovered = onDiscovered;
    }

    public string Name => ToolName;

    public const string ToolName = "mcp_discover";

    public string Description =>
        "Discover tools exposed by connected MCP servers. Call this first to see what MCP tools are available. "
        + "Without serverId: lists every connected server with its tool count. "
        + "With serverId: lists that server's tools (externalName, remoteName, description). "
        + "Then call the listed name verbatim, e.g. mcp_discover({\"serverId\":\"fs\"}) "
        + "then call mcp_fs_read_file with its documented arguments such as {\"file_path\":\"...\"}.";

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
            PromptBrief = "Discover MCP servers/tools before calling",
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

            var sb = new StringBuilder();
            sb.AppendLine("Connected MCP servers:");
            foreach (var s in servers)
            {
                sb.AppendLine(
                    $"- {s.Id} ({s.Name}) [{s.Status}] tools={s.ToolCount}"
                        + (string.IsNullOrEmpty(s.ErrorMessage) ? "" : $" error={s.ErrorMessage}")
                );
            }

            sb.AppendLine(
                "Call mcp_discover with a serverId to list that server's tools, "
                    + "then call the listed externalName verbatim, e.g. mcp_fs_read_file."
            );
            return Task.FromResult(ToolResult.Ok(sb.ToString()));
        }

        var tools = _listTools(serverId);
        NotifyDiscovered(tools);
        if (tools.Count == 0)
        {
            return Task.FromResult(
                ToolResult.Ok(
                    $"MCP server '{serverId}' has no mapped tools (not connected or still loading)."
                )
            );
        }

        var body = new StringBuilder();
        body.AppendLine(
            $"Tools for MCP server '{serverId}' (call the externalName verbatim as listed):"
        );
        int shown = 0;
        bool truncated = false;
        foreach (var tool in tools)
        {
            if (tool == null)
            {
                continue;
            }

            string line = BuildToolLine(tool);
            if (body.Length + line.Length + 1 > MaxOutputChars - TailReserveChars)
            {
                truncated = true;
                break;
            }

            body.AppendLine(line);
            shown++;
        }

        if (truncated)
        {
            body.AppendLine($"...（工具过多，仅展示前 {shown} 个；请用 serverId 分查所需工具。）");
        }

        body.AppendLine(
            "Call the tool by its full externalName, e.g. mcp_discover({\"serverId\":\"fs\"}) "
                + "then call mcp_fs_read_file with its documented arguments such as {\"file_path\":\"...\"}."
        );

        return Task.FromResult(ToolResult.Ok(body.ToString()));
    }

    private void NotifyDiscovered(IReadOnlyList<McpToolViewDto> tools)
    {
        if (_onDiscovered == null || tools == null || tools.Count == 0)
        {
            return;
        }

        try
        {
            _onDiscovered(
                tools
                    .Where(t => t != null && !string.IsNullOrWhiteSpace(t.ExternalName))
                    .Select(t => t.ExternalName.Trim())
                    .ToList()
            );
        }
        catch
        {
            // 发现回调仅做激活记账，不得打断发现回文。
        }
    }

    private static string BuildToolLine(McpToolViewDto tool)
    {
        string brief = (tool.Description ?? string.Empty)
            .Replace("\r", " ")
            .Replace("\n", " ")
            .Trim();
        string line =
            "- "
            + tool.ExternalName
            + " (remote: "
            + tool.RemoteName
            + "): "
            + brief
            + " "
            + BuildParamsSummary(tool.ParametersJson);
        return TruncateByRunes(line, MaxToolLineChars);
    }

    private static string BuildParamsSummary(string? parametersJson)
    {
        try
        {
            string normalized = McpSchemaNormalizer.Normalize(parametersJson);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return "params: {}";
            }

            using var doc = JsonDocument.Parse(normalized);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "params: {}";
            }

            var requiredNames = new List<string>();
            if (
                root.TryGetProperty("required", out var requiredEl)
                && requiredEl.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var item in requiredEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? name = item.GetString();
                        if (!string.IsNullOrEmpty(name))
                        {
                            requiredNames.Add(name);
                        }
                    }
                }
            }

            var props = new List<string>();
            int totalProps = 0;
            if (
                root.TryGetProperty("properties", out var propsEl)
                && propsEl.ValueKind == JsonValueKind.Object
            )
            {
                foreach (var prop in propsEl.EnumerateObject())
                {
                    totalProps++;
                    if (props.Count >= MaxPropsPerTool)
                    {
                        continue;
                    }

                    string type = "?";
                    if (
                        prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("type", out var typeEl)
                        && typeEl.ValueKind == JsonValueKind.String
                    )
                    {
                        string? typeName = typeEl.GetString();
                        if (!string.IsNullOrWhiteSpace(typeName))
                        {
                            type = typeName;
                        }
                    }

                    string marker = requiredNames.Contains(prop.Name) ? string.Empty : "?";
                    props.Add(prop.Name + marker + ":" + type);
                }
            }

            if (totalProps > MaxPropsPerTool)
            {
                props.Add("..." + (totalProps - MaxPropsPerTool) + " more");
            }

            return "params: {required:["
                + string.Join(", ", requiredNames)
                + "], props:["
                + string.Join(", ", props)
                + "]}";
        }
        catch (JsonException)
        {
            return "params: {}";
        }
    }

    private static string TruncateByRunes(string value, int maxRunes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        int count = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            count++;
        }

        if (count <= maxRunes)
        {
            return value;
        }

        return string.Concat(value.EnumerateRunes().Take(maxRunes));
    }
}
