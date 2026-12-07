using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 分页整服拒绝：页数上限、重复游标、非字符串游标、单服总量上限。
/// 纯传输替身，不触碰共享注册表，无需串行集合。
/// </summary>
public sealed class McpListPagingRejectionTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement ToolsPage(int start, int count, string? nextCursor)
    {
        var builder = new StringBuilder("{\"tools\":[");
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder
                .Append("{\"name\":\"tool")
                .Append(start + i)
                .Append("\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}");
        }

        builder.Append(']');
        if (nextCursor != null)
        {
            builder.Append(",\"nextCursor\":\"").Append(nextCursor).Append('"');
        }

        builder.Append('}');
        return El(builder.ToString());
    }

    [Fact]
    public async Task ListTools_Exceeding100Pages_ThrowsLimitExceeded()
    {
        var requests = 0;
        var transport = new FakeMcpTransport(
            (method, _) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                requests++;
                return ToolsPage(0, 1, "page-" + requests);
            }
        );

        var client = new McpProtocolClient(transport, "overflow");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ListToolsAsync(CancellationToken.None)
        );

        Assert.Contains("exceeded 100 pages", ex.Message);
        Assert.Equal(McpProtocolClient.MaxListPages, requests);
    }

    [Fact]
    public async Task ListTools_DuplicateCursor_ThrowsInvalidResponse()
    {
        var transport = new FakeMcpTransport(
            (method, parameters) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                bool second =
                    parameters.HasValue
                    && parameters.Value.TryGetProperty("cursor", out var cursor)
                    && cursor.GetString() == "dup";
                return second ? ToolsPage(1, 1, "dup") : ToolsPage(0, 1, "dup");
            }
        );

        var client = new McpProtocolClient(transport, "dup");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ListToolsAsync(CancellationToken.None)
        );

        Assert.Contains("INVALID_RESPONSE", ex.Message);
    }

    [Fact]
    public async Task ListTools_NonStringCursor_ThrowsInvalidResponse()
    {
        var transport = new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.ToolsList
                    ? El("{\"tools\":[],\"nextCursor\":123}")
                    : El("{}")
        );

        var client = new McpProtocolClient(transport, "badcursor");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ListToolsAsync(CancellationToken.None)
        );

        Assert.Contains("INVALID_RESPONSE", ex.Message);
    }

    [Fact]
    public async Task ListTools_ExceedingMaxToolsPerServer_ThrowsLimitExceeded()
    {
        var page = 0;
        var transport = new FakeMcpTransport(
            (method, _) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                page++;
                return ToolsPage((page - 1) * 50, 50, "bulk-" + page);
            }
        );

        var client = new McpProtocolClient(transport, "bulk");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ListToolsAsync(CancellationToken.None)
        );

        Assert.Contains("200", ex.Message);
    }

    [Fact]
    public async Task ListResources_DuplicateCursor_ThrowsInvalidResponse()
    {
        var calls = 0;
        var transport = new FakeMcpTransport(
            (method, _) =>
            {
                if (method != McpProtocolClient.Methods.ResourcesList)
                {
                    return El("{}");
                }

                calls++;
                return calls == 1
                    ? El(
                        "{\"resources\":[{\"uri\":\"res://a\",\"name\":\"a\"}],\"nextCursor\":\"dup\"}"
                    )
                    : El("{\"resources\":[],\"nextCursor\":\"dup\"}");
            }
        );

        var client = new McpProtocolClient(transport, "resdup");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.ListResourcesAsync(CancellationToken.None)
        );

        Assert.Contains("INVALID_RESPONSE", ex.Message);
    }
}

/// <summary>
/// 整服拒绝的连接侧效果：超限发现整服失败且零工具注册。
/// 触碰共享动态 schema 注册表，与其它管理器用例共用串行集合。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class McpWholeServerRejectionTests
{
    private sealed class InMemoryConfigStore : IMcpServerConfigStore
    {
        private readonly Dictionary<string, McpServerConfig> _items =
            new(StringComparer.OrdinalIgnoreCase);

        public string ConfigPath => "in-memory://servers.json";

        public InMemoryConfigStore Add(McpServerConfig config)
        {
            _items[config.Id] = config;
            return this;
        }

        public IReadOnlyList<McpServerConfig> List() => _items.Values.ToList();

        public McpServerConfig? Get(string id) =>
            id != null && _items.TryGetValue(id, out var config) ? config : null;

        public bool Contains(string id) => id != null && _items.ContainsKey(id);

        public McpServerConfig Upsert(
            McpServerConfig config,
            IReadOnlyDictionary<string, string?>? secrets
        )
        {
            _items[config.Id] = config;
            return config;
        }

        public bool SetEnabled(string id, bool enabled)
        {
            if (!_items.TryGetValue(id, out var config))
            {
                return false;
            }

            _items[id] = config with { Enabled = enabled };
            return true;
        }

        public bool Remove(string id) => id != null && _items.Remove(id);

        public string GetSecretPlain(string id, string key) => string.Empty;

        public IReadOnlyList<McpCredentialViewDto> GetCredentialViews(McpServerConfig config) =>
            Array.Empty<McpCredentialViewDto>();
    }

    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Connect_WithOverLimitTools_RejectsWholeServerWithZeroTools()
    {
        var page = 0;
        var store = new InMemoryConfigStore().Add(McpTransportProtocolSupport.OverflowConfig());
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport(
                (method, _) =>
                {
                    if (method != McpProtocolClient.Methods.ToolsList)
                    {
                        return El("{\"protocolVersion\":\"2025-06-18\"}");
                    }

                    page++;
                    var builder = new StringBuilder("{\"tools\":[");
                    for (int i = 0; i < 50; i++)
                    {
                        if (i > 0)
                        {
                            builder.Append(',');
                        }

                        builder
                            .Append("{\"name\":\"overflow")
                            .Append((page - 1) * 50 + i)
                            .Append("\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}");
                    }

                    builder.Append("],\"nextCursor\":\"overflow-").Append(page).Append("\"}");
                    return El(builder.ToString());
                }
            )
        );

        var result = await manager.ConnectAsync("overflow");

        Assert.False(result.Ok);
        Assert.Equal(McpErrorCodes.ConnectError, result.Code);
        Assert.Empty(
            registry.ToolNames.Where(n =>
                n.StartsWith("mcp_overflow_", StringComparison.OrdinalIgnoreCase)
            )
        );
        Assert.Equal("error", manager.ListServerDtos().Single(s => s.Id == "overflow").Status);
    }
}

/// <summary>
/// 调用预算超时：悬挂的 server 在预算内被唤醒并标记超时，不永久悬挂。
/// </summary>
public sealed class McpCallTimeoutTests
{
    private sealed class HangingHandler : HttpMessageHandler
    {
        private readonly TimeSpan _hang;

        public HangingHandler(TimeSpan hang) => _hang = hang;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            await Task.Delay(_hang, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
        }
    }

    [Fact]
    public async Task StreamableHttp_HangingServer_SurfacesTimeoutMarker()
    {
        var client = new HttpClient(new HangingHandler(TimeSpan.FromSeconds(5)));
        await using var transport = new StreamableHttpTransport(
            McpTransportProtocolSupport.StreamableConfig(),
            "demo",
            () => client
        );
        transport.CallTimeoutBudgetMsOverride = 60;
        await transport.OpenAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<McpTransportException>(
            () => transport.SendRequestAsync("tools/list", null, CancellationToken.None)
        );

        Assert.Contains("TIMEOUT", ex.Message);
    }
}

/// <summary>
/// 反向请求拒绝：server 发起的 method+id 请求统一回方法不支持，不挂起在途等待。
/// </summary>
public sealed class McpReverseRequestTests
{
    private sealed class ReverseHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            string body =
                request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            lock (Bodies)
            {
                Bodies.Add(body);
            }

            HttpResponseMessage response;
            if (body.Contains("tools/list", StringComparison.Ordinal))
            {
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"server/ping\"}\n\n",
                        Encoding.UTF8,
                        "text/event-stream"
                    ),
                };
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
            }

            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task StreamableHttp_ReverseRequest_RepliesMethodNotSupported()
    {
        var handler = new ReverseHandler();
        var client = new HttpClient(handler);
        await using var transport = new StreamableHttpTransport(
            McpTransportProtocolSupport.StreamableConfig(),
            "demo",
            () => client
        );
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");

        var ex = await Assert.ThrowsAsync<McpTransportException>(
            () => protocol.ListToolsAsync(CancellationToken.None)
        );
        Assert.Contains("Unavailable", ex.Message);
        Assert.Contains("INVALID_RESPONSE", ex.Message);

        string? replyBody = null;
        for (int i = 0; i < 100 && replyBody == null; i++)
        {
            await Task.Delay(50);
            lock (handler.Bodies)
            {
                replyBody = handler.Bodies.FirstOrDefault(b =>
                    b.Contains("-32601", StringComparison.Ordinal)
                );
            }
        }

        Assert.NotNull(replyBody);
        Assert.Contains("\"id\":99", replyBody);
    }
}

/// <summary>
/// 取消语义：调用方取消时在途等待被唤醒，并尽力而为补发取消通知。
/// </summary>
public sealed class McpCancellationNoticeTests
{
    private sealed class CancellableHangHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            string body =
                request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            lock (Bodies)
            {
                Bodies.Add(body);
            }

            if (body.Contains("notifications/cancelled", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
            }

            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task StreamableHttp_CancelledRequest_SendsCancelledNoticeBestEffort()
    {
        var handler = new CancellableHangHandler();
        var client = new HttpClient(handler);
        await using var transport = new StreamableHttpTransport(
            McpTransportProtocolSupport.StreamableConfig(),
            "demo",
            () => client
        );
        await transport.OpenAsync(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        Task<JsonElement> pending = transport.SendRequestAsync("tools/list", null, cts.Token);

        for (int i = 0; i < 100; i++)
        {
            lock (handler.Bodies)
            {
                if (handler.Bodies.Count > 0)
                {
                    break;
                }
            }

            await Task.Delay(50);
        }

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        string? notice = null;
        for (int i = 0; i < 100 && notice == null; i++)
        {
            await Task.Delay(50);
            lock (handler.Bodies)
            {
                notice = handler.Bodies.FirstOrDefault(b =>
                    b.Contains("notifications/cancelled", StringComparison.Ordinal)
                );
            }
        }

        Assert.NotNull(notice);
        Assert.Contains("\"requestId\":1", notice);
        Assert.Contains("cancelled", notice);
    }
}

internal static class McpTransportProtocolSupport
{
    internal static McpServerConfig StreamableConfig() =>
        new(
            "demo",
            "Demo",
            true,
            McpTransports.StreamableHttp,
            null,
            Array.Empty<string>(),
            "https://example.com/mcp",
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );

    internal static McpServerConfig OverflowConfig() =>
        new(
            "overflow",
            "Overflow",
            true,
            McpTransports.Stdio,
            "cmd",
            Array.Empty<string>(),
            null,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );
}
