using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

// 调度映射验收：UNKNOWN_TOOL 后缀建议（只建议不代调）、歧义给候选、无命中不瞎猜、坏 JSON 判 INVALID_JSON_ARGUMENTS。
// 动态校验注册表与桥事件队列是进程级全局共享：多管理器同名工具键会互相覆盖与清理，
// 并行会把在测 schema 提前反注册成 UNKNOWN_TOOL 抖动，故与其它管理器用例共用串行集合。
[Collection("HostBridgeEventQueue")]
public sealed class McpDispatchSuggestionTests
{
    private sealed class InMemoryStore : IMcpServerConfigStore
    {
        private readonly Dictionary<string, McpServerConfig> _items =
            new(StringComparer.OrdinalIgnoreCase);

        public string ConfigPath => "in-memory://servers.json";

        public InMemoryStore Add(McpServerConfig c)
        {
            _items[c.Id] = c;
            return this;
        }

        public IReadOnlyList<McpServerConfig> List() => _items.Values.ToList();

        public McpServerConfig? Get(string id) =>
            id != null && _items.TryGetValue(id, out var c) ? c : null;

        public bool Contains(string id) => id != null && _items.ContainsKey(id);

        public McpServerConfig Upsert(
            McpServerConfig c,
            IReadOnlyDictionary<string, string?>? secrets
        )
        {
            _items[c.Id] = c;
            return c;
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

        public IReadOnlyList<McpCredentialViewDto> GetCredentialViews(McpServerConfig c) =>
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

    private static FakeMcpTransport ToolsTransport(params string[] remoteNames)
    {
        string toolsJson =
            "{\"tools\":["
            + string.Join(
                ",",
                remoteNames.Select(n =>
                    $"{{\"name\":\"{n}\",\"description\":\"d\",\"inputSchema\":{{\"type\":\"object\",\"properties\":{{}}}}}}"
                )
            )
            + "]}";
        return new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.ToolsList
                    ? JsonDocument.Parse(toolsJson).RootElement
                    : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
        );
    }

    private static ToolContext Ctx() =>
        new()
        {
            WorkspaceRoot = System.IO.Path.GetTempPath(),
            WorkspaceId = "w",
            SessionId = "s",
            DataRoot = System.IO.Path.GetTempPath(),
        };

    [Fact]
    public async Task DefaultPrefix_UniqueRemote_SuggestsExternalName()
    {
        var store = new InMemoryStore().Add(Config("default"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("default")).Ok);

        var r = await reg.DispatchAsync(
            new ToolCallDto("c1", "default.read_file", "{}"),
            Ctx(),
            activeTools: null
        );

        Assert.False(r.Success);
        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
        Assert.Contains("mcp_default_read_file", r.Error);
        Assert.Contains("\"suggestion\":\"mcp_default_read_file\"", r.ErrorPayloadJson);
    }

    [Fact]
    public async Task BareRemoteName_Unique_SuggestsExternalName()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var r = await reg.DispatchAsync(
            new ToolCallDto("c1", "read_file", "{}"),
            Ctx(),
            activeTools: null
        );

        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
        Assert.Contains("mcp_fs_read_file", r.Error);
    }

    [Fact]
    public async Task AmbiguousRemote_GivesCandidates_NotSingleSuggestion()
    {
        var store = new InMemoryStore().Add(Config("fs")).Add(Config("default"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);
        Assert.True((await manager.ConnectAsync("default")).Ok);

        var r = await reg.DispatchAsync(
            new ToolCallDto("c1", "read_file", "{}"),
            Ctx(),
            activeTools: null
        );

        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
        Assert.Contains("candidates", r.ErrorPayloadJson);
        Assert.DoesNotContain("\"suggestion\"", r.ErrorPayloadJson);
    }

    [Fact]
    public async Task NoMatch_NoSuggestion_DoesNotBlindGuess()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var r = await reg.DispatchAsync(
            new ToolCallDto("c1", "totally_unknown", "{}"),
            Ctx(),
            activeTools: null
        );

        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
        Assert.DoesNotContain("\"suggestion\"", r.ErrorPayloadJson);
    }

    [Fact]
    public async Task Adapter_BadJson_ReturnsInvalidJsonArguments()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var r = await reg.DispatchAsync(
            new ToolCallDto("c1", "mcp_fs_read_file", "{bad json"),
            Ctx(),
            activeTools: null
        );

        Assert.False(r.Success);
        Assert.Equal("INVALID_JSON_ARGUMENTS", r.ErrorCode);
    }
}
