using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

// MCP 调用链路回归矩阵：声明可见性 × 发现 × 纠错 × 校验 × 执行（coding/full 双预设锁定）。
// 动态校验注册表与桥事件队列是进程级全局共享：多管理器同名工具键会互相覆盖与清理，
// 并行会把在测 schema 提前反注册成 UNKNOWN_TOOL 抖动，故与其它管理器用例共用串行集合。
[Collection("HostBridgeEventQueue")]
public sealed class McpCallingChainTests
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

    // ---- 声明：coding 含 mcp_discover、不含 mcp_*；full 同（Hidden 约束） ----
    [Fact]
    public async Task Declaration_Coding_HasDiscover_NoMcpTools()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var active = ToolPreset.ResolveActiveSet(reg.ToolNames, cfg: null); // 默认 coding
        var defs = reg.GetActiveDefinitions(active);

        Assert.Contains(defs, d => d.Name == "mcp_discover");
        Assert.DoesNotContain(
            defs,
            d => d.Name.StartsWith("mcp_", StringComparison.Ordinal) && d.Name != "mcp_discover"
        );
    }

    [Fact]
    public async Task Declaration_Full_StillNoMcpTools()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("read_file")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var defs = reg.GetActiveDefinitions(null); // full

        Assert.Contains(defs, d => d.Name == "mcp_discover");
        Assert.DoesNotContain(
            defs,
            d => d.Name.StartsWith("mcp_", StringComparison.Ordinal) && d.Name != "mcp_discover"
        );
    }

    // ---- 发现：无 serverId 列 server；带 serverId 列工具 externalName 升序 ----
    [Fact]
    public async Task Discover_ListsServersAndTools()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        await using var manager = new McpClientManager(
            store,
            reg,
            _ => ToolsTransport("zeta", "alpha")
        );
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        var servers = await reg.DispatchAsync(
            new ToolCallDto("c1", "mcp_discover", "{}"),
            Ctx(),
            activeTools: null
        );
        Assert.True(servers.Success, servers.Error);
        Assert.Contains("fs", servers.Output);

        var tools = await reg.DispatchAsync(
            new ToolCallDto("c2", "mcp_discover", "{\"serverId\":\"fs\"}"),
            Ctx(),
            activeTools: null
        );
        Assert.True(tools.Success, tools.Error);
        Assert.Contains("mcp_fs_alpha", tools.Output);
        Assert.Contains("mcp_fs_zeta", tools.Output);
        int iAlpha = tools.Output.IndexOf("mcp_fs_alpha", StringComparison.Ordinal);
        int iZeta = tools.Output.IndexOf("mcp_fs_zeta", StringComparison.Ordinal);
        Assert.True(iAlpha < iZeta, "externalName 应升序");
    }

    // ---- 纠错：default.* 只给建议文本、本轮仍 UNKNOWN_TOOL、不代调 ----
    [Fact]
    public async Task Correction_DefaultPrefix_SuggestsButDoesNotDispatch()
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

        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
        Assert.Contains("mcp_default_read_file", r.Error);
    }

    // ---- 执行：坏 JSON 判 INVALID_JSON_ARGUMENTS ----
    [Fact]
    public async Task Execution_BadJson_InvalidJsonArguments()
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
            new ToolCallDto("c1", "mcp_fs_read_file", "{bad"),
            Ctx(),
            activeTools: null
        );

        Assert.Equal("INVALID_JSON_ARGUMENTS", r.ErrorCode);
    }

    // ---- 执行：路径越界码 MCP_PATH_OUTSIDE_WORKSPACE ----
    [Fact]
    public async Task Execution_PathOutsideWorkspace()
    {
        var store = new InMemoryStore().Add(Config("fs"));
        var reg = new ToolRegistry(registerBuiltIns: false);
        var transport = new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.ToolsList
                    ? JsonDocument
                        .Parse(
                            "{\"tools\":[{\"name\":\"read_file\",\"description\":\"d\",\"inputSchema\":{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"}}}}]}"
                        )
                        .RootElement
                    : JsonDocument.Parse("{\"protocolVersion\":\"2024-11-05\"}").RootElement
        );
        await using var manager = new McpClientManager(store, reg, _ => transport);
        Assert.True((await manager.ConnectAsync("fs")).Ok);

        string outside = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "..",
            "outside-" + Guid.NewGuid().ToString("N") + ".txt"
        );
        var r = await reg.DispatchAsync(
            new ToolCallDto(
                "c1",
                "mcp_fs_read_file",
                "{\"file_path\":\"" + outside.Replace("\\", "/") + "\"}"
            ),
            Ctx(),
            activeTools: null
        );

        Assert.False(r.Success);
        Assert.Equal(McpErrorCodes.PathOutsideWorkspace, r.ErrorCode);
    }
}
