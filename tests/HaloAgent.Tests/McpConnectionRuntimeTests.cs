using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 连接运行时回归：同乘防风暴 / 失败指纹省税 / 探测重握 / 指纹感知更新 / 缓存逐出 / 会话分组取消。
/// 触碰共享动态 schema 注册表与桥事件队列，与其它管理器用例共用串行集合。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class McpConnectionRuntimeTests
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

    private sealed class EmptyObservable : IObservable<JsonElement>
    {
        public static readonly EmptyObservable Instance = new();

        public IDisposable Subscribe(IObserver<JsonElement> observer)
        {
            observer.OnCompleted();
            return new EmptyDisposable();
        }

        private sealed class EmptyDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class ScriptTransport : IMcpTransport
    {
        private readonly Func<string, JsonElement> _answer;
        private readonly int _openDelayMs;
        private int _openCount;
        private readonly List<string> _methods = new();
        private readonly object _gate = new();

        public ScriptTransport(Func<string, JsonElement> answer, int openDelayMs = 0)
        {
            _answer = answer;
            _openDelayMs = openDelayMs;
        }

        public int OpenCount => _openCount;

        public IReadOnlyList<string> Methods
        {
            get
            {
                lock (_gate)
                {
                    return _methods.ToList();
                }
            }
        }

        public async Task OpenAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _openCount);
            if (_openDelayMs > 0)
            {
                await Task.Delay(_openDelayMs, ct).ConfigureAwait(false);
            }
        }

        public Task<JsonElement> SendRequestAsync(
            string method,
            JsonElement? parameters,
            CancellationToken ct
        )
        {
            lock (_gate)
            {
                _methods.Add(method);
            }

            JsonElement result = _answer(method);
            return Task.FromResult(
                result.ValueKind == JsonValueKind.Undefined ? result : result.Clone()
            );
        }

        public Task SendNotificationAsync(
            string method,
            JsonElement? parameters,
            CancellationToken ct
        ) => Task.CompletedTask;

        public IObservable<JsonElement> Notifications => EmptyObservable.Instance;

        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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

    private static JsonElement ToolsAnswer(params string[] names) =>
        JsonDocument
            .Parse(
                "{\"tools\":["
                    + string.Join(
                        ",",
                        names.Select(n =>
                            "{\"name\":\""
                            + n
                            + "\",\"description\":\"d\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}"
                        )
                    )
                    + "]}"
            )
            .RootElement.Clone();

    private static JsonElement ProtocolAnswer() =>
        JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement.Clone();

    private static JsonElement CallAnswer() =>
        JsonDocument
            .Parse("{\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}")
            .RootElement.Clone();

    private static Func<string, JsonElement> AnswerFor(params string[] tools) =>
        method =>
            method == McpProtocolClient.Methods.ToolsList
                ? ToolsAnswer(tools)
                : method == McpProtocolClient.Methods.ToolsCall
                    ? CallAnswer()
                    : ProtocolAnswer();

    private static ToolContext Ctx(string sessionId, string root) =>
        new()
        {
            WorkspaceRoot = root,
            WorkspaceId = "w",
            SessionId = sessionId,
            DataRoot = root,
        };

    [Fact]
    public async Task ConcurrentConnect_SharesSingleHandshake()
    {
        var store = new InMemoryConfigStore().Add(Config("w5storm"));
        var created = new List<ScriptTransport>();
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ =>
            {
                var t = new ScriptTransport(AnswerFor("echo"), openDelayMs: 300);
                lock (created)
                {
                    created.Add(t);
                }

                return t;
            }
        );

        var tasks = Enumerable
            .Range(0, 8)
            .Select(_ => Task.Run(() => manager.ConnectAsync("w5storm")))
            .ToList();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Ok, r.Message));
        Assert.Single(created);
        Assert.Equal(1, created[0].OpenCount);
        Assert.Single(manager.Connections.Single(c => c.Config.Id == "w5storm").Tools);
    }

    [Fact]
    public async Task FailedConnect_IsCachedUntilPinRetry()
    {
        var store = new InMemoryConfigStore().Add(Config("w5bad"));
        var transport = new ScriptTransport(_ => throw new McpTransportException("进程启动失败"));
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => transport
        );

        var first = await manager.ConnectAsync("w5bad");
        Assert.False(first.Ok);
        Assert.Equal(McpErrorCodes.ConnectError, first.Code);
        Assert.Equal(1, transport.OpenCount);

        var second = await manager.ConnectAsync("w5bad");
        Assert.False(second.Ok);
        Assert.Equal(McpErrorCodes.ConnectError, second.Code);
        Assert.Equal(1, transport.OpenCount);

        var retry = await manager.ConnectAsync("w5bad", true);
        Assert.False(retry.Ok);
        Assert.Equal(2, transport.OpenCount);
        Assert.Equal("error", manager.ListServerDtos().Single(s => s.Id == "w5bad").Status);
    }

    [Fact]
    public async Task UpsertLabelKeepsConnection_CommandRefreshes()
    {
        var store = new InMemoryConfigStore().Add(Config("w5cfg"));
        var created = new List<ScriptTransport>();
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ =>
            {
                var t = new ScriptTransport(AnswerFor("a"));
                created.Add(t);
                return t;
            }
        );

        Assert.True((await manager.ConnectAsync("w5cfg")).Ok);
        Assert.Single(created);

        var renamed = store.Get("w5cfg")! with { Name = "新名称" };
        var labelResult = await manager.UpsertAsync(renamed, null);
        Assert.True(labelResult.Ok, labelResult.Message);
        Assert.Single(created);
        Assert.Equal("connected", manager.ListServerDtos().Single(s => s.Id == "w5cfg").Status);

        var commandChanged = store.Get("w5cfg")! with { Command = "other-cmd" };
        var commandResult = await manager.UpsertAsync(commandChanged, null);
        Assert.True(commandResult.Ok, commandResult.Message);
        Assert.Equal(2, created.Count);
        Assert.Equal("connected", manager.ListServerDtos().Single(s => s.Id == "w5cfg").Status);
    }

    [Fact]
    public async Task CacheFull_EvictsLeastRecentlyUsed()
    {
        // 保持 10 个已连接（低于装配上限），其余以“连后断开”占位凑满 64 缓存，再触摸已连接组，
        // 使最久未用必落在从未触摸的断开组里。
        var store = new InMemoryConfigStore();
        for (int i = 0; i < McpClientManager.MaxCachedConnections; i++)
        {
            store.Add(Config("w5s" + i));
        }

        store.Add(Config("w5fresh"));
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => new ScriptTransport(AnswerFor("t"))
        );

        const int connected = 10;
        for (int i = 0; i < connected; i++)
        {
            Assert.True((await manager.ConnectAsync("w5s" + i)).Ok);
        }

        for (int i = connected; i < McpClientManager.MaxCachedConnections; i++)
        {
            Assert.True((await manager.ConnectAsync("w5s" + i)).Ok);
            Assert.True((await manager.DisconnectAsync("w5s" + i)).Ok);
        }

        await Task.Delay(60);
        for (int i = 0; i < connected; i++)
        {
            Assert.True((await manager.ConnectAsync("w5s" + i, true)).Ok);
        }

        var fresh = await manager.ConnectAsync("w5fresh");
        Assert.True(fresh.Ok, fresh.Message);

        var ids = manager
            .Connections.Select(c => c.Config.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(McpClientManager.MaxCachedConnections, ids.Count);
        Assert.Contains("w5fresh", ids);
        for (int i = 0; i < connected; i++)
        {
            Assert.Contains("w5s" + i, ids);
        }

        int missing = Enumerable
            .Range(connected, McpClientManager.MaxCachedConnections - connected)
            .Count(i => !ids.Contains("w5s" + i));
        Assert.Equal(1, missing);
    }

    [Fact]
    public void SessionCancel_OnlyCancelsOwnGroup()
    {
        var calls = new McpCallRegistry();
        using var sourceA = new CancellationTokenSource();
        using var sourceB = new CancellationTokenSource();
        using var sourceC = new CancellationTokenSource();

        var tokenA1 = calls.Link("sess-a", sourceA.Token, out var ownedA1);
        var tokenA2 = calls.Link("sess-a", sourceB.Token, out var ownedA2);
        var tokenB = calls.Link("sess-b", sourceC.Token, out var ownedB);

        calls.CancelSessionCalls("sess-a");

        Assert.True(tokenA1.IsCancellationRequested);
        Assert.True(tokenA2.IsCancellationRequested);
        Assert.False(tokenB.IsCancellationRequested);
        Assert.False(sourceA.IsCancellationRequested);

        calls.Release("sess-a", ownedA1);
        calls.Release("sess-a", ownedA2);
        calls.Release("sess-b", ownedB);
        calls.DisposeAll();
    }

    [Fact]
    public async Task AdapterSessionCancel_StopsOnlyOwnCall()
    {
        using var fixture = new McpTestFixture();
        var calls = new McpCallRegistry();
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) =>
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                ct.ThrowIfCancellationRequested();
                return new CallToolResult { Text = "ok" };
            },
        };
        var adapter = new McpToolAdapter(
            "mcp_w5srv_slow",
            "w5srv",
            "W5Srv",
            "slow",
            "slow",
            "{\"type\":\"object\",\"properties\":{}}",
            invoker,
            null,
            null,
            false,
            calls,
            null
        );

        // 替身 Handler 为同步阻塞：必须后台启动，否则测试线程卡在调用内等不到取消。
        var pending = Task.Run(
            () =>
                adapter.ExecuteAsync(
                    new ToolCallDto("c1", "mcp_w5srv_slow", "{}"),
                    Ctx("sess-a", fixture.Root)
                )
        );
        await Task.Delay(500);
        calls.CancelSessionCalls("sess-a");
        var result = await pending;

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Cancelled, result.ErrorCode);
    }

    [Fact]
    public async Task InvokePrechecks_BlockWithoutTransport()
    {
        var store = new InMemoryConfigStore().Add(Config("w5gate"));
        var transport = new ScriptTransport(AnswerFor("echo"));
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => transport
        );
        Assert.True((await manager.ConnectAsync("w5gate")).Ok);
        var args = JsonDocument.Parse("{}").RootElement;

        var unknown = await manager.InvokeAsync("w5gate", "nope", args);
        Assert.False(unknown.Success);
        Assert.Equal(McpErrorCodes.ToolNotFound, unknown.ErrorCode);

        await manager.DisconnectAsync("w5gate");
        var down = await manager.InvokeAsync("w5gate", "echo", args);
        Assert.False(down.Success);
        Assert.Equal(McpErrorCodes.Unavailable, down.ErrorCode);

        store.Upsert(store.Get("w5gate")! with { Command = "changed" }, null);
        var stale = await manager.InvokeAsync("w5gate", "echo", args);
        Assert.False(stale.Success);
        Assert.Equal(McpErrorCodes.Unavailable, stale.ErrorCode);

        Assert.DoesNotContain(transport.Methods, m => m == McpProtocolClient.Methods.ToolsCall);

        Assert.True((await manager.ConnectAsync("w5gate")).Ok);
        var ok = await manager.InvokeAsync("w5gate", "echo", args);
        Assert.True(ok.Success);
        Assert.Contains(transport.Methods, m => m == McpProtocolClient.Methods.ToolsCall);
    }

    [Fact]
    public async Task TestConnection_BypassesDisabledWithoutWriting()
    {
        var store = new InMemoryConfigStore().Add(Config("w5off", enabled: false));
        await using var manager = new McpClientManager(
            store,
            new ToolRegistry(registerBuiltIns: false),
            _ => new ScriptTransport(AnswerFor("echo"))
        );

        var probe = await manager.TestConnectionAsync("w5off");
        Assert.True(probe.Ok, probe.Message);
        Assert.False(store.Get("w5off")!.Enabled);
        Assert.Equal("connected", manager.ListServerDtos().Single(s => s.Id == "w5off").Status);
    }
}
