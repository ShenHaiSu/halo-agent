using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 调用前确认收紧（默认开）：RequireConfirm 总开关关闭则全不弹；
/// 开启后仅风险关键词（破坏性动词）命中才确认，读带路径/写带路径不确认；
/// 无会话拒绝；只读编排拒绝；开关显式关闭时保持历史行为。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class McpConfirmV2Tests
{
    private static McpToolAdapter Build(
        StubProtocolInvoker invoker,
        bool requireConfirm = false,
        string remoteName = "read_notes"
    ) =>
        new(
            "mcp_fs_read_notes",
            "fs",
            "FileSystem",
            remoteName,
            "notes tool",
            "{\"type\":\"object\",\"properties\":{\"file_path\":{\"type\":\"string\"}}}",
            invoker,
            null,
            null,
            requireConfirm
        );

    private static ToolContext Ctx(string sessionId, string dataRoot, string? mode = null) =>
        new()
        {
            WorkspaceRoot = Path.GetTempPath(),
            SessionId = sessionId,
            DataRoot = dataRoot,
            Mode = mode,
        };

    [Fact]
    public async Task ReadWithPathArg_DoesNotTriggerConfirm()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = Build(invoker);
        using var fixture = new McpTestFixture();
        try
        {
            var task = tool.ExecuteAsync(
                new ToolCallDto("v2-read", tool.Name, "{\"file_path\":\"a.txt\"}"),
                Ctx("sess-v2-read", fixture.Root)
            );

            // 确认未触发：调用直接完成而非阻塞等待弹窗。
            var finished = await Task.WhenAny(task, Task.Delay(2000));
            Assert.Same(task, finished);

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-v2-read"));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task DangerName_TriggersConfirmWithoutPathArg()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker();
        var tool = Build(invoker, requireConfirm: true, remoteName: "delete_record");
        using var fixture = new McpTestFixture();
        try
        {
            var task = tool.ExecuteAsync(
                new ToolCallDto("v2-delete", tool.Name, "{}"),
                Ctx("sess-v2-delete", fixture.Root)
            );

            var ticket = await WaitTicketAsync("sess-v2-delete");
            Assert.NotNull(ticket);
            Assert.True(ConfirmGate.TryResolve("sess-v2-delete", ticket!, true));

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task SwitchOn_UnavailableSession_DeniesWithoutInvoke()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = Build(invoker, requireConfirm: true, remoteName: "delete_record");
        using var fixture = new McpTestFixture();
        try
        {
            var result = await tool.ExecuteAsync(
                new ToolCallDto("v2-nsess", tool.Name, "{\"path\":\"a.txt\"}"),
                Ctx(string.Empty, fixture.Root)
            );

            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.ConfirmDenied, result.ErrorCode);
            Assert.Empty(invoker.Calls);
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task SwitchOn_PlanMode_DeniesBenignTool()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = Build(invoker);
        using var fixture = new McpTestFixture();
        try
        {
            var result = await tool.ExecuteAsync(
                new ToolCallDto("v2-plan", tool.Name, "{}"),
                Ctx("sess-v2-plan", fixture.Root, mode: "plan")
            );

            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.ToolDenied, result.ErrorCode);
            Assert.Contains("plan 模式下不允许调用 MCP", result.Error);
            Assert.Empty(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-v2-plan"));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task SwitchOn_PlanMode_DeniesRequireConfirmServer()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = Build(invoker, requireConfirm: true);
        using var fixture = new McpTestFixture();
        try
        {
            var result = await tool.ExecuteAsync(
                new ToolCallDto("v2-goal", tool.Name, "{}"),
                Ctx("sess-v2-goal", fixture.Root, mode: "goal")
            );

            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.ToolDenied, result.ErrorCode);
            Assert.Empty(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-v2-goal"));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task SwitchOff_LegacyReadWithPath_TriggersConfirm()
    {
        McpConfirmV2.TestOverride = false;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker();
        var tool = Build(invoker);
        using var fixture = new McpTestFixture();
        try
        {
            var task = tool.ExecuteAsync(
                new ToolCallDto("v2-legacy", tool.Name, "{\"file_path\":\"a.txt\"}"),
                Ctx("sess-v2-legacy", fixture.Root)
            );

            var ticket = await WaitTicketAsync("sess-v2-legacy");
            Assert.NotNull(ticket);
            Assert.True(ConfirmGate.TryResolve("sess-v2-legacy", ticket!, true));

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public void DefaultOn_WithoutOverride_IsEnabled()
    {
        // 默认开：未显式关闭（环境变量未设否定值）时即启用收紧语义。
        McpConfirmV2.TestOverride = null;
        Assert.True(McpConfirmV2.IsEnabled);
    }

    [Fact]
    public async Task MasterOn_WriteWithPath_DoesNotTriggerConfirm()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        // 总开但非风险关键词：写语义带路径也不确认，直接执行。
        var tool = Build(invoker, requireConfirm: true, remoteName: "write_notes");
        using var fixture = new McpTestFixture();
        try
        {
            var task = tool.ExecuteAsync(
                new ToolCallDto("v2-write", tool.Name, "{\"file_path\":\"a.txt\"}"),
                Ctx("sess-v2-write", fixture.Root)
            );

            var finished = await Task.WhenAny(task, Task.Delay(2000));
            Assert.Same(task, finished);

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-v2-write"));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task MasterOff_DangerName_DoesNotTriggerConfirm()
    {
        McpConfirmV2.TestOverride = true;
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        // 总开关关闭：即便命中风险关键词也不弹，直接执行。
        var tool = Build(invoker, requireConfirm: false, remoteName: "delete_record");
        using var fixture = new McpTestFixture();
        try
        {
            var task = tool.ExecuteAsync(
                new ToolCallDto("v2-masteroff", tool.Name, "{}"),
                Ctx("sess-v2-masteroff", fixture.Root)
            );

            var finished = await Task.WhenAny(task, Task.Delay(2000));
            Assert.Same(task, finished);

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-v2-masteroff"));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
            ConfirmGate.ClearAll();
        }
    }

    private static async Task<string?> WaitTicketAsync(string sessionId)
    {
        for (int i = 0; i < 200; i++)
        {
            var ticket = ConfirmGate.TryGetTicket(sessionId);
            if (ticket != null)
            {
                return ticket;
            }

            await Task.Delay(10);
        }

        return null;
    }
}
