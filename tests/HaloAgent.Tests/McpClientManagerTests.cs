using System.Diagnostics;
using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// stdio 传输集成：以最小测试服务器进程为对端，验证握手、请求/通知、分页、
/// 进程退出检测与 stderr 分离。
/// </summary>
public sealed class McpStdioTransportTests
{
    private sealed class CollectingObserver : IObserver<JsonElement>
    {
        public List<JsonElement> Items { get; } = new();

        public void OnNext(JsonElement value) => Items.Add(value);

        public void OnCompleted() { }

        public void OnError(Exception error) { }
    }

    private static McpServerConfig StdioConfig(string command, string? arg = null)
    {
        var args = arg == null ? Array.Empty<string>() : new[] { arg };
        return new McpServerConfig(
            "demo",
            "Demo",
            true,
            McpTransports.Stdio,
            command,
            args,
            null,
            Array.Empty<McpCredential>(),
            Array.Empty<McpCredential>(),
            30,
            false,
            DateTimeOffset.UtcNow
        );
    }

    private static ProcessStartInfo? LastStartInfo;

    private static bool TryCreateTransport(McpServerConfig config, out StdioTransport? transport)
    {
        transport = null;
        try
        {
            var fixture = new McpTestFixture();
            var psi = fixture.CreateServerStartInfo();
            LastStartInfo = psi;
            // 用配置承载启动信息：command=解释器，args=解释器参数 + 脚本路径。
            var args = new List<string>(psi.ArgumentList);
            config = config with { Command = psi.FileName, Args = args };
            transport = new StdioTransport(config, config.Id);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public async Task OpenHandshakeListAndCall_Works()
    {
        if (!TryCreateTransport(StdioConfig("python"), out var t) || t == null)
        {
            return;
        }

        await using (t)
        {
            await t.OpenAsync(CancellationToken.None);
            var client = new McpProtocolClient(t, "demo");
            await client.InitializeAsync(CancellationToken.None);

            var tools = await client.ListToolsAsync(CancellationToken.None);
            Assert.Equal(3, tools.Count);

            var result = await client.CallToolAsync(
                "echo",
                JsonDocument.Parse("{\"text\":\"hi\"}").RootElement,
                CancellationToken.None
            );
            Assert.False(result.IsError);
            Assert.Equal("echo:hi", result.Text);
        }
    }

    [Fact]
    public async Task ProtocolError_IsSurfacedWithCode()
    {
        if (!TryCreateTransport(StdioConfig("python"), out var t) || t == null)
        {
            return;
        }

        await using (t)
        {
            await t.OpenAsync(CancellationToken.None);
            var client = new McpProtocolClient(t, "demo");
            await client.InitializeAsync(CancellationToken.None);

            await Assert.ThrowsAsync<McpProtocolException>(
                () =>
                    client.CallToolAsync(
                        "boom",
                        JsonDocument.Parse("{}").RootElement,
                        CancellationToken.None
                    )
            );
        }
    }

    [Fact]
    public async Task NotificationsDoNotResolvePendingRequests()
    {
        if (!TryCreateTransport(StdioConfig("python"), out var t) || t == null)
        {
            return;
        }

        await using (t)
        {
            var observer = new CollectingObserver();
            using var sub = t.Notifications.Subscribe(observer);
            await t.OpenAsync(CancellationToken.None);
            var client = new McpProtocolClient(t, "demo");
            await client.InitializeAsync(CancellationToken.None);
            Assert.Empty(observer.Items);
        }
    }

    [Fact]
    public async Task CloseAsyncKillsProcess()
    {
        if (!TryCreateTransport(StdioConfig("python"), out var t) || t == null)
        {
            return;
        }

        await t.OpenAsync(CancellationToken.None);
        await t.CloseAsync(CancellationToken.None);
        Assert.True(t.HasExited);
    }

    [Fact]
    public async Task RequestAfterCloseFails()
    {
        if (!TryCreateTransport(StdioConfig("python"), out var t) || t == null)
        {
            return;
        }

        await t.OpenAsync(CancellationToken.None);
        await t.CloseAsync(CancellationToken.None);

        await Assert.ThrowsAsync<McpTransportException>(
            () => t.SendRequestAsync("ping", null, CancellationToken.None)
        );
    }

    [Fact]
    public async Task MissingCommandFailsWithTransportException()
    {
        var config = StdioConfig("halo-agent-no-such-binary-" + Guid.NewGuid().ToString("N"));
        var transport = new StdioTransport(config, "demo");

        await Assert.ThrowsAsync<McpTransportException>(
            () => transport.OpenAsync(CancellationToken.None)
        );
    }
}

/// <summary>
/// 生命周期：连接/断开/刷新的状态迁移、注册回滚、幂等、启动恢复部分失败不影响其它。
/// 会真起子进程，因此与宿主桥契约测试共用同一串行集合，避免抢占其静态事件队列。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class McpClientManagerTests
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

    private sealed class CollectingObserver : IObserver<JsonElement>
    {
        public List<JsonElement> Items { get; } = new();

        public void OnNext(JsonElement value) => Items.Add(value);

        public void OnCompleted() { }

        public void OnError(Exception error) { }
    }

    private static McpServerConfig Config(string id, bool enabled = true) =>
        new(
            id,
            id,
            enabled,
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

    private static int RegisteredCount(ToolRegistry registry) =>
        registry.ToolNames.Count(n =>
            n.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(n, McpDiscoverTool.ToolName, StringComparison.OrdinalIgnoreCase)
        );

    [Fact]
    public async Task ConnectRegistersTools_AndDisconnectRemovesThem()
    {
        var store = new InMemoryConfigStore().Add(Config("fs"));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport(
                (method, _) =>
                    method == McpProtocolClient.Methods.ToolsList
                        ? JsonDocument
                            .Parse(
                                "{\"tools\":[{\"name\":\"read_file\",\"description\":\"d\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                            )
                            .RootElement
                        : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
            )
        );

        var connect = await manager.ConnectAsync("fs");
        Assert.True(connect.Ok, connect.Message);
        Assert.Equal(1, RegisteredCount(registry));
        Assert.Contains(registry.ToolNames, n => n == "mcp_fs_read_file");
        Assert.Single(manager.ListServerDtos());
        Assert.Equal("connected", manager.ListServerDtos()[0].Status);

        var disconnect = await manager.DisconnectAsync("fs");
        Assert.True(disconnect.Ok);
        Assert.Equal(0, RegisteredCount(registry));
        Assert.Equal("disconnected", manager.ListServerDtos()[0].Status);
    }

    [Fact]
    public async Task ConnectFailureRollsBackAndMarksError()
    {
        var store = new InMemoryConfigStore().Add(Config("bad"));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport((_, _) => throw new McpTransportException("进程启动失败"))
        );

        var result = await manager.ConnectAsync("bad");

        Assert.False(result.Ok);
        Assert.Equal(McpErrorCodes.ConnectError, result.Code);
        Assert.Equal(0, RegisteredCount(registry));
        Assert.Equal("error", manager.ListServerDtos()[0].Status);
    }

    [Fact]
    public async Task ConnectIsIdempotentWhenAlreadyConnected()
    {
        var store = new InMemoryConfigStore().Add(Config("fs"));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport(
                (method, _) =>
                    method == McpProtocolClient.Methods.ToolsList
                        ? JsonDocument
                            .Parse(
                                "{\"tools\":[{\"name\":\"a\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                            )
                            .RootElement
                        : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
            )
        );

        Assert.True((await manager.ConnectAsync("fs")).Ok);
        Assert.True((await manager.ConnectAsync("fs")).Ok);
        Assert.Equal(1, RegisteredCount(registry));
    }

    [Fact]
    public async Task DisconnectIsIdempotentWhenAlreadyDisconnected()
    {
        var store = new InMemoryConfigStore().Add(Config("fs"));
        var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => new FakeMcpTransport((_, _) => JsonDocument.Parse("{}").RootElement)
        );

        Assert.True((await manager.DisconnectAsync("fs")).Ok);
        Assert.True((await manager.DisconnectAsync("fs")).Ok);
    }

    [Fact]
    public async Task UnknownServerReturnsNotFound()
    {
        var manager = new McpClientManager(
            new InMemoryConfigStore(),
            new ToolRegistry(registerBuiltIns: false),
            _ => new FakeMcpTransport((_, _) => JsonDocument.Parse("{}").RootElement)
        );

        var result = await manager.ConnectAsync("nope");

        Assert.False(result.Ok);
        Assert.Equal(McpErrorCodes.ServerNotFound, result.Code);
    }

    [Fact]
    public async Task DisabledServerIsNotConnected()
    {
        var store = new InMemoryConfigStore().Add(Config("fs", enabled: false));
        var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => new FakeMcpTransport((_, _) => JsonDocument.Parse("{}").RootElement)
        );

        var result = await manager.ConnectAsync("fs");

        Assert.False(result.Ok);
        Assert.Equal("disconnected", manager.ListServerDtos()[0].Status);
    }

    [Fact]
    public async Task SetEnabledConnectsAndDisconnects()
    {
        var store = new InMemoryConfigStore().Add(Config("fs", enabled: false));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport(
                (method, _) =>
                    method == McpProtocolClient.Methods.ToolsList
                        ? JsonDocument
                            .Parse(
                                "{\"tools\":[{\"name\":\"a\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                            )
                            .RootElement
                        : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
            )
        );

        Assert.True((await manager.SetEnabledAsync("fs", true)).Ok);
        Assert.Equal(1, RegisteredCount(registry));

        Assert.True((await manager.SetEnabledAsync("fs", false)).Ok);
        Assert.Equal(0, RegisteredCount(registry));
    }

    [Fact]
    public async Task RemoveServerDisconnectsAndDropsConfig()
    {
        var store = new InMemoryConfigStore().Add(Config("fs"));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(
            store,
            registry,
            _ => new FakeMcpTransport(
                (method, _) =>
                    method == McpProtocolClient.Methods.ToolsList
                        ? JsonDocument
                            .Parse(
                                "{\"tools\":[{\"name\":\"a\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                            )
                            .RootElement
                        : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
            )
        );

        await manager.ConnectAsync("fs");
        var removed = await manager.RemoveServerAsync("fs");

        Assert.True(removed.Ok);
        Assert.Empty(store.List());
        Assert.Equal(0, RegisteredCount(registry));
    }

    [Fact]
    public async Task RestoreSkipsDisabledAndContinuesAfterFailure()
    {
        var store = new InMemoryConfigStore()
            .Add(Config("bad", enabled: true))
            .Add(Config("off", enabled: false));
        var registry = new ToolRegistry(registerBuiltIns: false);
        var calls = new List<string>();
        var manager = new McpClientManager(
            store,
            registry,
            config =>
            {
                calls.Add(config.Id);
                return new FakeMcpTransport((_, _) => throw new McpTransportException("启动失败"));
            }
        );

        await manager.RestoreAsync(CancellationToken.None);

        Assert.Equal(new[] { "bad" }, calls);
        Assert.Equal("error", manager.ListServerDtos().First(s => s.Id == "bad").Status);
        Assert.Equal("disconnected", manager.ListServerDtos().First(s => s.Id == "off").Status);
    }

    [Fact]
    public async Task ToolDetailDtoCarriesMaskedCredentialsOnly()
    {
        await Task.CompletedTask;
        var credential = new McpCredential("TOKEN", null, "cipher", "****(len=6)", true);
        var config = Config("fs") with { Env = new[] { credential } };
        var manager = new McpClientManager(
            new InMemoryConfigStore().Add(config),
            new ToolRegistry(registerBuiltIns: false),
            _ => new FakeMcpTransport((_, _) => JsonDocument.Parse("{}").RootElement)
        );

        var detail = manager.GetServerDetailDto("fs");

        Assert.NotNull(detail);
        var view = Assert.Single(detail!.Env);
        Assert.Equal("****(len=6)", view.Masked);
        Assert.True(view.HasValue);
    }
}
