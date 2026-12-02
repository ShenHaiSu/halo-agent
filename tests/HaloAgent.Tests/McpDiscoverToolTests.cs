using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>发现式元工具：无 serverId 列 server 概览，带 serverId 列工具，空态友好。</summary>
public sealed class McpDiscoverToolTests
{
    private static McpDiscoverTool Build(
        IReadOnlyList<McpServerListItemDto> servers,
        Func<string, IReadOnlyList<McpToolViewDto>> tools
    ) => new(() => servers, tools);

    [Fact]
    public async Task NoServerId_ListsServers()
    {
        var servers = new[]
        {
            new McpServerListItemDto("fs", "FS", true, "stdio", "connected", 3, null),
        };
        var tool = Build(servers, _ => Array.Empty<McpToolViewDto>());

        var result = await tool.ExecuteAsync(
            new ToolCallDto("1", "mcp_discover", "{}"),
            new ToolContext()
        );

        Assert.True(result.Success);
        Assert.Contains("fs", result.Output);
        Assert.Contains("tools=3", result.Output);
    }

    [Fact]
    public async Task NoServers_ReturnsFriendlyEmpty()
    {
        var tool = Build(Array.Empty<McpServerListItemDto>(), _ => Array.Empty<McpToolViewDto>());

        var result = await tool.ExecuteAsync(
            new ToolCallDto("1", "mcp_discover", "{}"),
            new ToolContext()
        );

        Assert.True(result.Success);
        Assert.Contains("No MCP servers", result.Output);
    }

    [Fact]
    public async Task WithServerId_ListsTools()
    {
        var tools = new[] { new McpToolViewDto("mcp_fs_read_file", "read_file", "Read a file"), };
        var tool = Build(
            Array.Empty<McpServerListItemDto>(),
            id => id == "fs" ? tools : Array.Empty<McpToolViewDto>()
        );

        var result = await tool.ExecuteAsync(
            new ToolCallDto("1", "mcp_discover", "{\"serverId\":\"fs\"}"),
            new ToolContext()
        );

        Assert.True(result.Success);
        Assert.Contains("mcp_fs_read_file", result.Output);
        Assert.Contains("read_file", result.Output);
        Assert.Contains("verbatim", result.Output);
        Assert.Contains("mcp_discover({\"serverId\"", result.Output);
    }

    [Fact]
    public void Definition_IsDirectExposure()
    {
        var tool = Build(Array.Empty<McpServerListItemDto>(), _ => Array.Empty<McpToolViewDto>());
        var def = tool.GetDefinition();

        Assert.Equal("mcp_discover", def.Name);
        Assert.Equal(ToolExposure.Direct, def.Exposure);
    }
}
