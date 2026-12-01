using System.Reflection;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>远端工具声明（来自 tools/list）。</summary>
public sealed record McpRemoteTool(string Name, string Description, string InputSchemaJson);

/// <summary>工具调用结果（已把 content 段折叠为文本）。</summary>
public sealed class CallToolResult
{
    public bool IsError { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? StructuredContentJson { get; init; }
}

/// <summary>远端资源声明（来自 resources/list）。</summary>
public sealed record McpRemoteResource(
    string Uri,
    string Name,
    string Description,
    string? MimeType
);

/// <summary>远端提示模板声明（来自 prompts/list）。</summary>
public sealed record McpRemotePrompt(
    string Name,
    string Description,
    IReadOnlyList<string> Arguments
);

/// <summary>资源读取结果（文本内容折叠；二进制内容仅标注 mime 与大小，不内联）。</summary>
public sealed class ReadResourceResult
{
    public string Text { get; init; } = string.Empty;
    public bool HasBlob { get; init; }
}

/// <summary>提示模板获取结果（消息折叠为可读文本）。</summary>
public sealed class GetPromptResult
{
    public string Text { get; init; } = string.Empty;
}

/// <summary>协议调用抽象：适配器只依赖它，测试可注入替身。</summary>
public interface IMcpProtocolInvoker
{
    Task<CallToolResult> CallToolAsync(
        string remoteName,
        JsonElement arguments,
        CancellationToken ct
    );
}

/// <summary>
/// JSON-RPC 2.0 + MCP 方法集：握手、工具发现/调用、ping。
/// 只依赖 IMcpTransport，不碰进程/HttpClient 细节。
/// </summary>
public sealed class McpProtocolClient : IMcpProtocolInvoker, IAsyncDisposable
{
    /// <summary>本客户端首选的协议版本；握手时以 server 返回为准。</summary>
    public const string PreferredProtocolVersion = "2024-11-05";

    public const int MaxToolsPerServer = McpConfigDocumentParser.MaxToolsPerServer;

    /// <summary>方法名集中定义，便于跟随 MCP 规范演进。</summary>
    public static class Methods
    {
        public const string Initialize = "initialize";
        public const string Initialized = "notifications/initialized";
        public const string Ping = "ping";
        public const string ToolsList = "tools/list";
        public const string ToolsCall = "tools/call";
        public const string ResourcesList = "resources/list";
        public const string ResourcesRead = "resources/read";
        public const string PromptsList = "prompts/list";
        public const string PromptsGet = "prompts/get";
    }

    private readonly IMcpTransport _transport;
    private readonly string _serverId;
    private readonly object _handshakeLock = new();
    private bool _initialized;
    private bool _disposed;

    public McpProtocolClient(IMcpTransport transport, string? serverId = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _serverId = string.IsNullOrWhiteSpace(serverId) ? "mcp" : serverId!;
    }

    /// <summary>握手协商后的协议版本（以 server 返回为准）。</summary>
    public string? ProtocolVersion { get; private set; }

    /// <summary>server 声明的能力（原样保留，供后续按 capability 降级）。</summary>
    public JsonElement? ServerCapabilities { get; private set; }

    public async Task InitializeAsync(CancellationToken ct)
    {
        lock (_handshakeLock)
        {
            if (_initialized)
            {
                return;
            }
        }

        var parameters = JsonDocument
            .Parse(
                "{"
                    + "\"protocolVersion\":\""
                    + PreferredProtocolVersion
                    + "\",\"capabilities\":{},"
                    + "\"clientInfo\":{\"name\":\"HaloAgent\",\"version\":\""
                    + ResolveClientVersion()
                    + "\"}"
                    + "}"
            )
            .RootElement;

        var result = await _transport
            .SendRequestAsync(Methods.Initialize, parameters, ct)
            .ConfigureAwait(false);

        ProtocolVersion =
            result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("protocolVersion", out var pv)
            && pv.ValueKind == JsonValueKind.String
                ? pv.GetString()
                : PreferredProtocolVersion;

        if (
            result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("capabilities", out var caps)
        )
        {
            ServerCapabilities = caps.Clone();
        }

        await _transport.SendNotificationAsync(Methods.Initialized, null, ct).ConfigureAwait(false);

        lock (_handshakeLock)
        {
            _initialized = true;
        }

        HaloLogger.App.Info($"MCP server '{_serverId}' 握手完成，协议版本 {ProtocolVersion}。");
    }

    /// <summary>健康检查；server 不支持时返回 false（不抛）。</summary>
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            await _transport.SendRequestAsync(Methods.Ping, null, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn(
                $"MCP server '{_serverId}' 探活失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
            return false;
        }
    }

    /// <summary>发现工具（含 nextCursor 分页 + 上限；中途失败保留已收集项）。</summary>
    public async Task<IReadOnlyList<McpRemoteTool>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpRemoteTool>();
        string? cursor = null;
        do
        {
            JsonElement result;
            try
            {
                result = await _transport
                    .SendRequestAsync(
                        Methods.ToolsList,
                        cursor == null ? null : CursorParameters(cursor),
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的 tools/list 中断，保留已发现工具：{HaloLogger.MaskSensitiveText(ex.Message)}"
                );
                break;
            }

            if (
                result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("tools", out var arr)
                || arr.ValueKind != JsonValueKind.Array
            )
            {
                break;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (tools.Count >= MaxToolsPerServer)
                {
                    HaloLogger.App.Warn(
                        $"MCP server '{_serverId}' 的工具数超过上限 {MaxToolsPerServer}，已停止发现。"
                    );
                    return tools;
                }

                var tool = ParseTool(item);
                if (tool != null)
                {
                    tools.Add(tool);
                }
            }

            cursor =
                result.TryGetProperty("nextCursor", out var nc)
                && nc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nc.GetString())
                    ? nc.GetString()
                    : null;
        } while (cursor != null);

        return tools;
    }

    public async Task<CallToolResult> CallToolAsync(
        string remoteName,
        JsonElement arguments,
        CancellationToken ct
    )
    {
        var parameters = JsonDocument
            .Parse(
                JsonSerializer.Serialize(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["name"] = remoteName,
                        ["arguments"] =
                            arguments.ValueKind == JsonValueKind.Undefined
                                ? null
                                : arguments.Clone(),
                    }
                )
            )
            .RootElement;

        var result = await _transport
            .SendRequestAsync(Methods.ToolsCall, parameters, ct)
            .ConfigureAwait(false);
        return MapCallToolResult(result);
    }

    /// <summary>server 是否声明某能力域（如 "resources" / "prompts"）；无能力信息时按不支持处理。</summary>
    public bool SupportsCapability(string capability)
    {
        if (
            ServerCapabilities == null
            || ServerCapabilities.Value.ValueKind != JsonValueKind.Object
        )
        {
            return false;
        }

        return ServerCapabilities.Value.TryGetProperty(capability, out var cap)
            && cap.ValueKind != JsonValueKind.Null;
    }

    /// <summary>发现资源（含 nextCursor 分页 + 上限；中途失败保留已收集项）。</summary>
    public async Task<IReadOnlyList<McpRemoteResource>> ListResourcesAsync(CancellationToken ct)
    {
        var resources = new List<McpRemoteResource>();
        string? cursor = null;
        do
        {
            JsonElement result;
            try
            {
                result = await _transport
                    .SendRequestAsync(
                        Methods.ResourcesList,
                        cursor == null ? null : CursorParameters(cursor),
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的 resources/list 中断，保留已发现资源：{HaloLogger.MaskSensitiveText(ex.Message)}"
                );
                break;
            }

            if (
                result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("resources", out var arr)
                || arr.ValueKind != JsonValueKind.Array
            )
            {
                break;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (resources.Count >= MaxToolsPerServer)
                {
                    HaloLogger.App.Warn(
                        $"MCP server '{_serverId}' 的资源数超过上限 {MaxToolsPerServer}，已停止发现。"
                    );
                    return resources;
                }

                var resource = ParseResource(item);
                if (resource != null)
                {
                    resources.Add(resource);
                }
            }

            cursor =
                result.TryGetProperty("nextCursor", out var nc)
                && nc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nc.GetString())
                    ? nc.GetString()
                    : null;
        } while (cursor != null);

        return resources;
    }

    /// <summary>读取资源文本内容（二进制内容仅返回占位说明，不内联 blob）。</summary>
    public async Task<ReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct)
    {
        var parameters = JsonDocument
            .Parse(
                JsonSerializer.Serialize(
                    new Dictionary<string, object?>(StringComparer.Ordinal) { ["uri"] = uri }
                )
            )
            .RootElement;

        var result = await _transport
            .SendRequestAsync(Methods.ResourcesRead, parameters, ct)
            .ConfigureAwait(false);

        var texts = new List<string>();
        bool hasBlob = false;
        if (
            result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("contents", out var contents)
            && contents.ValueKind == JsonValueKind.Array
        )
        {
            foreach (var block in contents.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (
                    block.TryGetProperty("text", out var textEl)
                    && textEl.ValueKind == JsonValueKind.String
                )
                {
                    texts.Add(textEl.GetString() ?? string.Empty);
                }
                else if (block.TryGetProperty("blob", out _))
                {
                    hasBlob = true;
                }
            }
        }

        if (hasBlob && texts.Count == 0)
        {
            texts.Add("（该资源为二进制内容，未内联展示。）");
        }

        return new ReadResourceResult { Text = string.Join("\n", texts), HasBlob = hasBlob };
    }

    /// <summary>发现提示模板（含 nextCursor 分页 + 上限；中途失败保留已收集项）。</summary>
    public async Task<IReadOnlyList<McpRemotePrompt>> ListPromptsAsync(CancellationToken ct)
    {
        var prompts = new List<McpRemotePrompt>();
        string? cursor = null;
        do
        {
            JsonElement result;
            try
            {
                result = await _transport
                    .SendRequestAsync(
                        Methods.PromptsList,
                        cursor == null ? null : CursorParameters(cursor),
                        ct
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的 prompts/list 中断，保留已发现提示：{HaloLogger.MaskSensitiveText(ex.Message)}"
                );
                break;
            }

            if (
                result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("prompts", out var arr)
                || arr.ValueKind != JsonValueKind.Array
            )
            {
                break;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (prompts.Count >= MaxToolsPerServer)
                {
                    HaloLogger.App.Warn(
                        $"MCP server '{_serverId}' 的提示数超过上限 {MaxToolsPerServer}，已停止发现。"
                    );
                    return prompts;
                }

                var prompt = ParsePrompt(item);
                if (prompt != null)
                {
                    prompts.Add(prompt);
                }
            }

            cursor =
                result.TryGetProperty("nextCursor", out var nc)
                && nc.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nc.GetString())
                    ? nc.GetString()
                    : null;
        } while (cursor != null);

        return prompts;
    }

    /// <summary>获取提示模板并折叠为可读文本。</summary>
    public async Task<GetPromptResult> GetPromptAsync(
        string name,
        JsonElement arguments,
        CancellationToken ct
    )
    {
        var parameters = JsonDocument
            .Parse(
                JsonSerializer.Serialize(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["name"] = name,
                        ["arguments"] =
                            arguments.ValueKind == JsonValueKind.Undefined
                                ? null
                                : arguments.Clone(),
                    }
                )
            )
            .RootElement;

        var result = await _transport
            .SendRequestAsync(Methods.PromptsGet, parameters, ct)
            .ConfigureAwait(false);

        var texts = new List<string>();
        if (
            result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("messages", out var messages)
            && messages.ValueKind == JsonValueKind.Array
        )
        {
            foreach (var msg in messages.EnumerateArray())
            {
                if (msg.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string role =
                    msg.TryGetProperty("role", out var roleEl)
                    && roleEl.ValueKind == JsonValueKind.String
                        ? roleEl.GetString() ?? string.Empty
                        : string.Empty;
                string content =
                    msg.TryGetProperty("content", out var contentEl)
                    && contentEl.ValueKind == JsonValueKind.Object
                    && contentEl.TryGetProperty("text", out var textEl)
                    && textEl.ValueKind == JsonValueKind.String
                        ? textEl.GetString() ?? string.Empty
                        : string.Empty;
                texts.Add(string.IsNullOrEmpty(role) ? content : $"[{role}] {content}");
            }
        }

        return new GetPromptResult { Text = string.Join("\n", texts) };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    private static JsonElement CursorParameters(string cursor) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { cursor })).RootElement;

    private static McpRemoteTool? ParseTool(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (
            !item.TryGetProperty("name", out var nameEl)
            || nameEl.ValueKind != JsonValueKind.String
        )
        {
            return null;
        }

        string name = nameEl.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string description =
            item.TryGetProperty("description", out var descEl)
            && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString() ?? string.Empty
                : string.Empty;

        string schemaJson =
            item.TryGetProperty("inputSchema", out var schemaEl)
            && schemaEl.ValueKind == JsonValueKind.Object
                ? schemaEl.GetRawText()
                : "{\"type\":\"object\",\"properties\":{}}";

        return new McpRemoteTool(name, description, schemaJson);
    }

    private static McpRemoteResource? ParseResource(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!item.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string uri = uriEl.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        string name =
            item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString() ?? string.Empty
                : uri;
        string description =
            item.TryGetProperty("description", out var descEl)
            && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString() ?? string.Empty
                : string.Empty;
        string? mimeType =
            item.TryGetProperty("mimeType", out var mimeEl)
            && mimeEl.ValueKind == JsonValueKind.String
                ? mimeEl.GetString()
                : null;

        return new McpRemoteResource(uri, name, description, mimeType);
    }

    private static McpRemotePrompt? ParsePrompt(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (
            !item.TryGetProperty("name", out var nameEl)
            || nameEl.ValueKind != JsonValueKind.String
        )
        {
            return null;
        }

        string name = nameEl.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string description =
            item.TryGetProperty("description", out var descEl)
            && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString() ?? string.Empty
                : string.Empty;

        var arguments = new List<string>();
        if (
            item.TryGetProperty("arguments", out var argsEl)
            && argsEl.ValueKind == JsonValueKind.Array
        )
        {
            foreach (var arg in argsEl.EnumerateArray())
            {
                if (
                    arg.ValueKind == JsonValueKind.Object
                    && arg.TryGetProperty("name", out var an)
                    && an.ValueKind == JsonValueKind.String
                )
                {
                    arguments.Add(an.GetString() ?? string.Empty);
                }
            }
        }

        return new McpRemotePrompt(name, description, arguments);
    }

    private static CallToolResult MapCallToolResult(JsonElement result)
    {
        bool isError = false;
        var texts = new List<string>();

        if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("isError", out var errEl))
            {
                isError =
                    errEl.ValueKind == JsonValueKind.True
                    || (errEl.ValueKind == JsonValueKind.String && errEl.GetString() == "true");
            }

            if (
                result.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (
                        block.ValueKind == JsonValueKind.Object
                        && block.TryGetProperty("text", out var textEl)
                        && textEl.ValueKind == JsonValueKind.String
                    )
                    {
                        texts.Add(textEl.GetString() ?? string.Empty);
                    }
                }
            }
        }

        string? structured =
            result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("structuredContent", out var sc)
                ? sc.GetRawText()
                : null;

        return new CallToolResult
        {
            IsError = isError,
            Text = string.Join("\n", texts),
            StructuredContentJson = structured,
        };
    }

    private static string ResolveClientVersion()
    {
        try
        {
            var attr = Assembly
                .GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (attr != null && !string.IsNullOrWhiteSpace(attr.InformationalVersion))
            {
                string v = attr.InformationalVersion;
                int plus = v.IndexOf('+');
                return plus >= 0 ? v[..plus] : v;
            }

            return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0";
        }
        catch
        {
            return "0.0.0";
        }
    }
}
