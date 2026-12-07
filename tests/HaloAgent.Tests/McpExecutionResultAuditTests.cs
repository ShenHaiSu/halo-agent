using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

// 停止与结算：会话停止后在途调用经收尾等待再返回，审计落盘且无悬空等待。
[Collection("HostBridgeEventQueue")]
public sealed class McpStopSettlementTests
{
    private sealed class BlockingInvoker : IMcpProtocolInvoker
    {
        private int _pending;

        public int PendingCount => Volatile.Read(ref _pending);

        public async Task<CallToolResult> CallToolAsync(
            string remoteName,
            JsonElement arguments,
            CancellationToken ct
        )
        {
            Interlocked.Increment(ref _pending);
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return new CallToolResult { Text = "late" };
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    [Fact]
    public async Task CancelledCall_SettlesGracefullyAndAudits()
    {
        var invoker = new BlockingInvoker();
        var calls = new McpCallRegistry();
        var fixture = new McpTestFixture();
        try
        {
            var adapter = new McpToolAdapter(
                "mcp_fs_long_task",
                "fs",
                "FileSystem",
                "long_task",
                "a long task",
                "{\"type\":\"object\",\"properties\":{}}",
                invoker,
                callRegistry: calls
            );
            var context = new ToolContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                WorkspaceId = "w",
                SessionId = "stop-session",
                DataRoot = fixture.Root,
            };

            var running = adapter.ExecuteAsync(new ToolCallDto("c1", adapter.Name, "{}"), context);

            for (int i = 0; i < 250 && invoker.PendingCount == 0; i++)
            {
                await Task.Delay(20);
            }

            Assert.Equal(1, invoker.PendingCount);

            calls.CancelSessionCalls("stop-session");
            var result = await running;

            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.Cancelled, result.ErrorCode);
            Assert.Equal(0, invoker.PendingCount);

            string path = McpAuditLog.ResolvePath(fixture.Root);
            Assert.True(File.Exists(path));
            string[] lines = File.ReadAllLines(path);
            Assert.Single(lines);
            Assert.Contains("\"success\":false", lines[0]);
            Assert.Contains(McpErrorCodes.Cancelled, lines[0]);
        }
        finally
        {
            fixture.Dispose();
        }
    }
}

// 结果分流：图片只进图片集合，资源链接拼占位进正文；无图片通道时先拼占位透出。
[Collection("HostBridgeEventQueue")]
public sealed class McpResultContentSplitTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task ImageBlock_NeverEntersText_AndLinkStaysReadable()
    {
        const string payload = "aGVsbG8=";
        var transport = new FakeMcpTransport(
            (_, _) =>
                El(
                    "{\"content\":["
                        + "{\"type\":\"text\",\"text\":\"hello\"},"
                        + "{\"type\":\"resource_link\",\"uri\":\"file:///guide\",\"name\":\"Guide\"},"
                        + "{\"type\":\"image\",\"data\":\""
                        + payload
                        + "\",\"mimeType\":\"image/png\"},"
                        + "{\"type\":\"resource\",\"resource\":{\"uri\":\"file:///doc\",\"text\":\"embedded body\"}}"
                        + "],\"isError\":false}"
                )
        );
        var client = new McpProtocolClient(transport, "fs");

        var result = await client.CallToolAsync("show", El("{}"), CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("hello", result.Text);
        Assert.Contains("[resource link] Guide: file:///guide", result.Text);
        Assert.Contains("embedded body", result.Text);
        Assert.DoesNotContain(payload, result.Text);
        var image = Assert.Single(result.Images);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(payload, image.Data);
    }

    [Fact]
    public async Task CallResultImages_FallBackToPlaceholder()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) =>
                new CallToolResult
                {
                    Text = "done",
                    Images = new[] { new McpImageBlock("QUJD", "image/png") },
                },
        };
        var adapter = new McpToolAdapter(
            "mcp_fs_show",
            "fs",
            "FileSystem",
            "show",
            "show",
            "{\"type\":\"object\",\"properties\":{}}",
            invoker
        );

        var result = await adapter.ExecuteAsync(
            new ToolCallDto("c1", adapter.Name, "{}"),
            new ToolContext { WorkspaceRoot = Path.GetTempPath() }
        );

        Assert.True(result.Success);
        Assert.Contains("done", result.Output);
        Assert.Contains("[image: image/png, 4]", result.Output);
        Assert.DoesNotContain("QUJD", result.Output);
    }
}

// 连接审计：成功/失败各记一条，与调用审计落入同一文件。
[Collection("HostBridgeEventQueue")]
public sealed class McpConnectAuditTests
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
            id != null && _items.TryGetValue(id, out var c) ? c : null;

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
            if (!_items.TryGetValue(id, out var c))
            {
                return false;
            }

            _items[id] = c with { Enabled = enabled };
            return true;
        }

        public bool Remove(string id) => id != null && _items.Remove(id);

        public string GetSecretPlain(string id, string key) => string.Empty;

        public IReadOnlyList<McpCredentialViewDto> GetCredentialViews(McpServerConfig config) =>
            Array.Empty<McpCredentialViewDto>();
    }

    private static McpServerConfig Config(string id) =>
        new(
            id,
            id,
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

    private static FakeMcpTransport SuccessTransport() =>
        new(
            (method, _) =>
                method == McpProtocolClient.Methods.ToolsList
                    ? JsonDocument
                        .Parse(
                            "{\"tools\":[{\"name\":\"read_file\",\"description\":\"d\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                        )
                        .RootElement
                    : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
        );

    [Fact]
    public async Task ConnectSuccess_WritesOneAuditLine()
    {
        var fixture = new McpTestFixture();
        try
        {
            var manager = new McpClientManager(
                new InMemoryConfigStore().Add(Config("fs")),
                new ToolRegistry(registerBuiltIns: false),
                _ => SuccessTransport(),
                auditRoot: fixture.Root
            );

            var outcome = await manager.ConnectAsync("fs");

            Assert.True(outcome.Ok, outcome.Message);
            string[] lines = File.ReadAllLines(McpAuditLog.ResolvePath(fixture.Root));
            Assert.Single(lines);
            Assert.Contains("\"event\":\"connect\"", lines[0]);
            Assert.Contains("\"success\":true", lines[0]);
            Assert.Contains("\"toolCount\":1", lines[0]);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task ConnectFailure_WritesOneAuditLine()
    {
        var fixture = new McpTestFixture();
        try
        {
            var manager = new McpClientManager(
                new InMemoryConfigStore().Add(Config("bad")),
                new ToolRegistry(registerBuiltIns: false),
                _ => new FakeMcpTransport((_, _) => throw new McpTransportException("进程启动失败")),
                auditRoot: fixture.Root
            );

            var outcome = await manager.ConnectAsync("bad");

            Assert.False(outcome.Ok);
            Assert.Equal(McpErrorCodes.ConnectError, outcome.Code);
            string[] lines = File.ReadAllLines(McpAuditLog.ResolvePath(fixture.Root));
            Assert.Single(lines);
            Assert.Contains("\"event\":\"connect\"", lines[0]);
            Assert.Contains("\"success\":false", lines[0]);
            Assert.Contains(McpErrorCodes.ConnectError, lines[0]);
        }
        finally
        {
            fixture.Dispose();
        }
    }
}
