using System.Reflection;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>远端工具声明（来自 tools/list）。</summary>
public sealed record McpRemoteTool(string Name, string Description, string InputSchemaJson);

/// <summary>工具结果中的内联图片（base64 数据 + 类型；只进图片集合，绝不进 JSON 文本）。</summary>
public sealed class McpImageBlock
{
    public McpImageBlock(string data, string mimeType)
    {
        Data = data ?? string.Empty;
        MimeType = mimeType ?? string.Empty;
    }

    public string Data { get; }
    public string MimeType { get; }
}

/// <summary>工具调用结果（文本段折叠为文本；图片段分流进图片集合）。</summary>
public sealed class CallToolResult
{
    public bool IsError { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? StructuredContentJson { get; init; }
    public IReadOnlyList<McpImageBlock> Images { get; init; } = Array.Empty<McpImageBlock>();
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
    public const string PreferredProtocolVersion = "2025-06-18";

    public const int MaxToolsPerServer = McpConfigDocumentParser.MaxToolsPerServer;

    /// <summary>单次发现最多拉取页数；恶意 server 用循环游标可转死循环，超限整服拒绝。</summary>
    public const int MaxListPages = 100;

    private const int LimitExceededCode = -32000;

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

        using var connectBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectBudget.CancelAfter(McpConfigDocumentParser.ConnectTimeoutMs);

        JsonElement result;
        try
        {
            result = await _transport
                .SendRequestAsync(Methods.Initialize, parameters, connectBudget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的握手连接超时（TIMEOUT）。");
        }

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

    /// <summary>
    /// 分页拉取通用骨架：游标空结束，非字符串或重复游标判非法响应，
    /// 超页或超量整服拒绝，中途传输失败记日志后按握手失败整服拒绝。
    /// </summary>
    private async Task<IReadOnlyList<T>> ListPagedAsync<T>(
        string method,
        string entriesProperty,
        Func<JsonElement, T?> parseItem,
        CancellationToken ct
    )
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(McpConfigDocumentParser.DiscoveryTimeoutMs);

        var items = new List<T>();
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        int pages = 0;
        while (true)
        {
            if (pages >= MaxListPages)
            {
                throw new McpProtocolException(
                    LimitExceededCode,
                    $"MCP server '{_serverId}' 的 {method} 超过 {MaxListPages} 页上限（exceeded 100 pages），已整服拒绝。"
                );
            }

            JsonElement result;
            try
            {
                result = await _transport
                    .SendRequestAsync(
                        method,
                        cursor == null ? null : CursorParameters(cursor),
                        budget.Token
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"MCP server '{_serverId}' 的 {method} 未在预算内完成（did not finish inside its budget），已整服拒绝。"
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的 {method} 中断：{HaloLogger.MaskSensitiveText(ex.Message)}"
                );
                throw new McpTransportException(
                    $"MCP server '{_serverId}' 的 {method} 中断（Unavailable，handshake failed）：{HaloLogger.MaskSensitiveText(ex.Message)}",
                    ex
                );
            }

            if (
                result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty(entriesProperty, out var entries)
                || entries.ValueKind != JsonValueKind.Array
            )
            {
                break;
            }

            foreach (var entry in entries.EnumerateArray())
            {
                if (items.Count >= MaxToolsPerServer)
                {
                    throw new McpProtocolException(
                        LimitExceededCode,
                        $"MCP server '{_serverId}' 的 {method} 超过单服 {MaxToolsPerServer} 项上限，已整服拒绝。"
                    );
                }

                var item = parseItem(entry);
                if (item != null)
                {
                    items.Add(item);
                }
            }

            if (
                !result.TryGetProperty("nextCursor", out var nextCursor)
                || nextCursor.ValueKind == JsonValueKind.Null
            )
            {
                break;
            }

            if (nextCursor.ValueKind != JsonValueKind.String)
            {
                throw new McpProtocolException(
                    McpHttpTransportShared.InvalidResponseCode,
                    $"MCP server '{_serverId}' 的 {method} 返回了非字符串游标，已整服拒绝（INVALID_RESPONSE）。"
                );
            }

            string? next = nextCursor.GetString();
            if (string.IsNullOrWhiteSpace(next))
            {
                break;
            }

            if (!seenCursors.Add(next))
            {
                throw new McpProtocolException(
                    McpHttpTransportShared.InvalidResponseCode,
                    $"MCP server '{_serverId}' 的 {method} 返回了重复游标，已整服拒绝（INVALID_RESPONSE）。"
                );
            }

            cursor = next;
            pages++;
        }

        return items;
    }

    /// <summary>发现工具（分页拉满 100 页或 200 项即整服拒绝，不返回部分结果）。</summary>
    public Task<IReadOnlyList<McpRemoteTool>> ListToolsAsync(CancellationToken ct) =>
        ListPagedAsync(Methods.ToolsList, "tools", ParseTool, ct);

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

        using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callBudget.CancelAfter(McpConfigDocumentParser.CallTimeoutMs);

        JsonElement result;
        try
        {
            result = await _transport
                .SendRequestAsync(Methods.ToolsCall, parameters, callBudget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的工具调用超时（TIMEOUT）。");
        }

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

    /// <summary>发现资源（分页拉满 100 页或 200 项即整服拒绝，不返回部分结果）。</summary>
    public Task<IReadOnlyList<McpRemoteResource>> ListResourcesAsync(CancellationToken ct) =>
        ListPagedAsync(Methods.ResourcesList, "resources", ParseResource, ct);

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

        using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callBudget.CancelAfter(McpConfigDocumentParser.CallTimeoutMs);

        JsonElement result;
        try
        {
            result = await _transport
                .SendRequestAsync(Methods.ResourcesRead, parameters, callBudget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的资源读取超时（TIMEOUT）。");
        }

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

    /// <summary>发现提示模板（分页拉满 100 页或 200 项即整服拒绝，不返回部分结果）。</summary>
    public Task<IReadOnlyList<McpRemotePrompt>> ListPromptsAsync(CancellationToken ct) =>
        ListPagedAsync(Methods.PromptsList, "prompts", ParsePrompt, ct);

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

        using var callBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callBudget.CancelAfter(McpConfigDocumentParser.CallTimeoutMs);

        JsonElement result;
        try
        {
            result = await _transport
                .SendRequestAsync(Methods.PromptsGet, parameters, callBudget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的提示获取超时（TIMEOUT）。");
        }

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
        var images = new List<McpImageBlock>();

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
                    if (block.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? kind =
                        block.TryGetProperty("type", out var kindEl)
                        && kindEl.ValueKind == JsonValueKind.String
                            ? kindEl.GetString()
                            : null;

                    // 图片块只进图片集合：base64 进 JSON 文本会撑爆上下文，此处直接分流。
                    if (string.Equals(kind, "image", StringComparison.Ordinal))
                    {
                        if (
                            block.TryGetProperty("data", out var dataEl)
                            && dataEl.ValueKind == JsonValueKind.String
                        )
                        {
                            string mime =
                                block.TryGetProperty("mimeType", out var mimeEl)
                                && mimeEl.ValueKind == JsonValueKind.String
                                    ? mimeEl.GetString() ?? string.Empty
                                    : string.Empty;
                            images.Add(new McpImageBlock(dataEl.GetString() ?? string.Empty, mime));
                        }

                        continue;
                    }

                    // 嵌入式资源取正文；二进制资源不内联（与资源读取的占位策略一致）。
                    if (
                        string.Equals(kind, "resource", StringComparison.Ordinal)
                        && block.TryGetProperty("resource", out var embedded)
                        && embedded.ValueKind == JsonValueKind.Object
                    )
                    {
                        if (
                            embedded.TryGetProperty("text", out var embeddedText)
                            && embeddedText.ValueKind == JsonValueKind.String
                        )
                        {
                            texts.Add(embeddedText.GetString() ?? string.Empty);
                        }

                        continue;
                    }

                    // 资源链接拼可点占位进正文，前端直接渲染跳转。
                    if (string.Equals(kind, "resource_link", StringComparison.Ordinal))
                    {
                        string uri =
                            block.TryGetProperty("uri", out var uriEl)
                            && uriEl.ValueKind == JsonValueKind.String
                                ? uriEl.GetString() ?? string.Empty
                                : string.Empty;
                        string name =
                            block.TryGetProperty("name", out var nameEl)
                            && nameEl.ValueKind == JsonValueKind.String
                                ? nameEl.GetString() ?? string.Empty
                                : string.Empty;
                        texts.Add($"[resource link] {name}: {uri}");
                        continue;
                    }

                    if (
                        block.TryGetProperty("text", out var textEl)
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
            Images = images,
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
