using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Mcp;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// SSE / Streamable HTTP 传输：以脚本化 HttpMessageHandler 替身模拟 server，
/// 验证握手、请求/响应 id 关联、Header 凭据注入、SSE 单帧解析与错误码透传。
/// </summary>
public sealed class McpHttpTransportTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
            _responder = responder;

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return Task.FromResult(_responder(request));
        }
    }

    private static McpServerConfig HttpConfig(
        string transport,
        string url = "https://example.com/mcp"
    ) =>
        new(
            "demo",
            "Demo",
            true,
            transport,
            null,
            Array.Empty<string>(),
            url,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );

    private static HttpResponseMessage JsonResponse(string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage SseResponse(string data)
    {
        var content = new StringContent(data, Encoding.UTF8, "text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public async Task StreamableHttp_CapturesAndReplaysSessionId()
    {
        // 有状态会话：initialize 响应头下发 Mcp-Session-Id，后续请求必须回带。
        var handler = new StubHandler(req =>
        {
            var response =
                req.Method == HttpMethod.Post
                && req.Content is not null
                && req.Content.ReadAsStringAsync()
                    .GetAwaiter()
                    .GetResult()
                    .Contains("\"initialize\"")
                    ? JsonResponse(
                        "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2024-11-05\"}}"
                    )
                    : JsonResponse("{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[]}}");
            response.Headers.TryAddWithoutValidation("Mcp-Session-Id", "sess-123");
            return response;
        });
        var client = new HttpClient(handler);
        var config = HttpConfig(McpTransports.StreamableHttp);

        await using var transport = new StreamableHttpTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");
        await protocol.InitializeAsync(CancellationToken.None);
        await protocol.ListToolsAsync(CancellationToken.None);

        lock (handler.Requests)
        {
            // 第 1 个请求（initialize）响应后才捕获 session，故它本身不带；
            // 之后的请求（initialized 通知 + tools/list）都应回带。
            Assert.True(handler.Requests.Count >= 3);
            var initializedReq = handler.Requests[1];
            var toolsListReq = handler.Requests[2];
            foreach (var req in new[] { initializedReq, toolsListReq })
            {
                Assert.True(req.Headers.TryGetValues("Mcp-Session-Id", out var values));
                Assert.Equal("sess-123", Assert.Single(values!));
            }
        }
    }

    [Fact]
    public async Task StreamableHttp_JsonResponse_MatchesRequestId()
    {
        // 回包必须原样回显请求 id，否则会被判非法响应整服拒绝。
        var handler = new StubHandler(req =>
        {
            int id = 1;
            try
            {
                string sent = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "{}";
                using var frame = JsonDocument.Parse(sent);
                if (
                    frame.RootElement.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.Number
                )
                {
                    id = idEl.GetInt32();
                }
            }
            catch
            {
                // 解析失败则回默认 id。
            }

            return JsonResponse($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"ok\":true}}}}");
        });
        var client = new HttpClient(handler);
        var config = HttpConfig(McpTransports.StreamableHttp);

        await using var transport = new StreamableHttpTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");
        await protocol.InitializeAsync(CancellationToken.None);

        // initialize 用的是 id 1；再发一个 tools/list（id 2）。
        var tools = await protocol.ListToolsAsync(CancellationToken.None);
        Assert.Empty(tools);

        lock (handler.Requests)
        {
            // initialize 请求 + initialized 通知 + tools/list 请求 = 3 次 POST。
            Assert.Equal(3, handler.Requests.Count);
            Assert.All(
                handler.Requests,
                r =>
                {
                    Assert.Equal(HttpMethod.Post, r.Method);
                    Assert.Contains(
                        "application/json",
                        r.Headers.Accept.Select(h => h.MediaType ?? "")
                    );
                    Assert.Contains(
                        "text/event-stream",
                        r.Headers.Accept.Select(h => h.MediaType ?? "")
                    );
                }
            );
        }
    }

    [Fact]
    public async Task StreamableHttp_SseResponse_ParsesResult()
    {
        var handler = new StubHandler(_ =>
            SseResponse(
                "data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2024-11-05\"}}\n\n"
            )
        );
        var client = new HttpClient(handler);
        var config = HttpConfig(McpTransports.StreamableHttp);

        await using var transport = new StreamableHttpTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");
        await protocol.InitializeAsync(CancellationToken.None);

        Assert.Equal("2024-11-05", protocol.ProtocolVersion);
    }

    [Fact]
    public async Task StreamableHttp_InjectsHeaderCredential()
    {
        var credential = new McpCredential(
            "Authorization",
            "Bearer {{token}}",
            SecretProtector.Protect("secret-xyz"),
            "****",
            true
        );
        var config = HttpConfig(McpTransports.StreamableHttp) with
        {
            Headers = new[] { credential },
        };
        var handler = new StubHandler(_ =>
            JsonResponse("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}")
        );
        var client = new HttpClient(handler);

        await using var transport = new StreamableHttpTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");
        await protocol.InitializeAsync(CancellationToken.None);

        lock (handler.Requests)
        {
            Assert.All(
                handler.Requests,
                r =>
                {
                    Assert.True(r.Headers.TryGetValues("Authorization", out var values));
                    Assert.Equal("Bearer secret-xyz", Assert.Single(values!));
                }
            );
        }
    }

    [Fact]
    public async Task StreamableHttp_ErrorResponse_SurfacesProtocolException()
    {
        var handler = new StubHandler(_ =>
            JsonResponse(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32601,\"message\":\"no method\"}}"
            )
        );
        var client = new HttpClient(handler);
        var config = HttpConfig(McpTransports.StreamableHttp);

        await using var transport = new StreamableHttpTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");

        await Assert.ThrowsAsync<McpProtocolException>(
            () => protocol.InitializeAsync(CancellationToken.None)
        );
    }

    [Fact]
    public async Task Sse_PostAcceptedThenSseResult_MatchesRequestId()
    {
        // 确定性编排：POST 先被发送（此时 pending id=1 已登记），再放行 GET 长连接
        // 推送 initialize 结果；POST 返回 202 无体，响应经 SSE 回推按 id 关联。
        var postSent = new TaskCompletionSource();
        var handler = new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                postSent.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent(string.Empty),
                };
            }

            // GET：等 POST 发出后再推 SSE（确保 pending 已登记）。
            postSent.Task.Wait(CancellationToken.None);
            return SseResponse(
                "data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{}}}\n\n"
            );
        });
        var client = new HttpClient(handler);
        var config = HttpConfig(McpTransports.Sse, "https://example.com/sse");

        await using var transport = new SseTransport(config, "demo", () => client);
        await transport.OpenAsync(CancellationToken.None);
        var protocol = new McpProtocolClient(transport, "demo");
        await protocol.InitializeAsync(CancellationToken.None);

        Assert.Equal("2024-11-05", protocol.ProtocolVersion);
    }
}
