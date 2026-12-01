using System.IO;
using Host.Desktop.Core.Models;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>诊断：McpClientManager 构造后是否把 mcp_discover 注册进同一个 ToolRegistry。</summary>
public sealed class McpDiscoverRegistrationTests
{
    private static IMcpServerConfigStore TempStore()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "mcp-reg-" + Guid.NewGuid().ToString("N") + ".json"
        );
        return new McpServerConfigStore(path);
    }

    [Fact]
    public void Constructor_RegistersDiscoverIntoSameRegistry()
    {
        var store = TempStore();
        var registry = new ToolRegistry(registerBuiltIns: false);

        _ = new McpClientManager(store, registry);

        Assert.Contains("mcp_discover", registry.ToolNames);
        var def = registry.GetDefinitions().FirstOrDefault(d => d.Name == "mcp_discover");
        Assert.NotNull(def);
        Assert.Equal(ToolExposure.Direct, def!.Exposure);
    }

    [Fact]
    public async Task Dispose_RemovesDiscover()
    {
        var store = TempStore();
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(store, registry);
        Assert.Contains("mcp_discover", registry.ToolNames);

        await manager.DisposeAsync();

        Assert.DoesNotContain("mcp_discover", registry.ToolNames);
    }

    [Fact]
    public void RegisterToolsInto_SubRegistryGetsDiscover()
    {
        var store = TempStore();
        var mainReg = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(store, mainReg);

        // 模拟子代理独立 registry（ForSubRole 形态：不含内置 MCP）。
        var subReg = new ToolRegistry(registerBuiltIns: false);
        Assert.DoesNotContain("mcp_discover", subReg.ToolNames);

        manager.RegisterToolsInto(subReg);

        Assert.Contains("mcp_discover", subReg.ToolNames);
    }

    [Fact]
    public async Task Constructor_RegistersDiscoverSchema_EndToEndDispatch()
    {
        var store = TempStore();
        var registry = new ToolRegistry(registerBuiltIns: false);
        var manager = new McpClientManager(store, registry);
        try
        {
            // 校验层必须放行（回归：声明放行但 Validate 判 UNKNOWN_TOOL）。
            var validation = ToolCallValidator.Validate("mcp_discover", "{}");
            Assert.True(validation.Success);

            var ctx = new ToolContext
            {
                WorkspaceRoot = Path.GetTempPath(),
                WorkspaceId = "ws_test",
                SessionId = "sess_test",
                DataRoot = Path.GetTempPath(),
            };
            var result = await registry.DispatchAsync(
                new ToolCallDto("c1", "mcp_discover", "{}"),
                ctx
            );
            Assert.NotEqual("UNKNOWN_TOOL", result.ErrorCode);
        }
        finally
        {
            await manager.DisposeAsync();
            ToolCallValidator.UnregisterDynamicSchema(McpDiscoverTool.ToolName);
        }
    }
}
