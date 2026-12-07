using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 调用前确认门（新语义）：RequireConfirm 为总开关，关闭则全不弹；
/// 开启后仅风险关键词（破坏性动词）命中才在 CallToolAsync 之前阻塞；
/// 确认通过才执行；拒绝/超时/无法挂起都转结构化失败码，绝不误执行。
/// 开关显式关闭（MCP_CONFIRM_V2=0/false/off/no）时回退历史宽口径，仅作紧急退路。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class McpConfirmGateTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static McpToolAdapter Build(
        StubProtocolInvoker invoker,
        bool requireConfirm = false,
        string remoteName = "read_file"
    ) =>
        new(
            "mcp_fs_read_file",
            "fs",
            "FileSystem",
            remoteName,
            "read a file",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}",
            invoker,
            null,
            null,
            requireConfirm
        );

    [Fact]
    public async Task NonDangerTool_NoGate_InvokesDirectly()
    {
        // 非风险关键词工具：确认门根本不进入（RequireConfirm 总开关仅对破坏性动词生效），直接执行。
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = Build(invoker, requireConfirm: true);
        var fixture = new McpTestFixture();
        try
        {
            var result = await tool.ExecuteAsync(
                new ToolCallDto("c1", tool.Name, "{\"path\":\"a.txt\"}"),
                new ToolContext
                {
                    WorkspaceRoot = System.IO.Path.GetTempPath(),
                    SessionId = "",
                    DataRoot = fixture.Root,
                }
            );

            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
        }
        finally
        {
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task ConfirmApproved_ThenInvokesAndAudits()
    {
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "done" },
        };
        var tool = Build(invoker, requireConfirm: true, remoteName: "delete_file");
        var fixture = new McpTestFixture();
        try
        {
            var ctx = new ToolContext
            {
                WorkspaceRoot = System.IO.Path.GetTempPath(),
                SessionId = "sess-approve",
                DataRoot = fixture.Root,
            };

            var exec = tool.ExecuteAsync(
                new ToolCallDto("c2", tool.Name, "{\"path\":\"a.txt\"}"),
                ctx
            );

            // 等确认弹窗登记后，前端确认放行。
            var ticket = await WaitTicketAsync("sess-approve");
            Assert.True(ConfirmGate.TryResolve("sess-approve", ticket!, true));

            var result = await exec;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);

            string auditPath = McpAuditLog.ResolvePath(fixture.Root);
            Assert.True(File.Exists(auditPath));
            string audit = File.ReadAllText(auditPath);
            Assert.Contains("\"success\":true", audit);
            Assert.Contains("delete_file", audit);
            // 审计绝不含参数明文。
            Assert.DoesNotContain("a.txt", audit);
        }
        finally
        {
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task ConfirmDenied_DoesNotInvoke()
    {
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker();
        var tool = Build(invoker, requireConfirm: true, remoteName: "delete_file");

        try
        {
            var ctx = new ToolContext
            {
                WorkspaceRoot = System.IO.Path.GetTempPath(),
                SessionId = "sess-deny",
            };

            var exec = tool.ExecuteAsync(
                new ToolCallDto("c3", tool.Name, "{\"path\":\"a.txt\"}"),
                ctx
            );

            var ticket = await WaitTicketAsync("sess-deny");
            Assert.True(ConfirmGate.TryResolve("sess-deny", ticket!, false));

            var result = await exec;
            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.ConfirmDenied, result.ErrorCode);
            Assert.Empty(invoker.Calls);
        }
        finally
        {
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public async Task MasterOff_WriteTool_DoesNotTriggerConfirm()
    {
        ConfirmGate.ClearAll();
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "ok" },
        };
        // 总开关关闭：即便 remoteName 含写语义，确认门也不进入，直接执行。
        var tool = Build(invoker, requireConfirm: false, remoteName: "write_file");

        try
        {
            var ctx = new ToolContext
            {
                WorkspaceRoot = System.IO.Path.GetTempPath(),
                SessionId = "sess-write",
            };

            var task = tool.ExecuteAsync(
                new ToolCallDto("c4", tool.Name, "{\"path\":\"a.txt\"}"),
                ctx
            );

            var finished = await Task.WhenAny(task, Task.Delay(2000));
            Assert.Same(task, finished);

            var result = await task;
            Assert.True(result.Success);
            Assert.Single(invoker.Calls);
            Assert.Null(ConfirmGate.TryGetTicket("sess-write"));
        }
        finally
        {
            ConfirmGate.ClearAll();
        }
    }

    [Fact]
    public void ConfirmPolicy_LegacyMatchesWriteVerbsAndPathArgs()
    {
        // 历史宽口径断言：显式关闭收紧开关，还原旧或逻辑后验证。
        McpConfirmV2.TestOverride = false;
        try
        {
            Assert.True(ConfirmPolicy.Matches("delete_repo", El("{}")));
            Assert.True(ConfirmPolicy.Matches("read", El("{\"path\":\"x\"}")));
            Assert.False(ConfirmPolicy.Matches("list_issues", El("{\"state\":\"open\"}")));
        }
        finally
        {
            McpConfirmV2.TestOverride = null;
        }
    }

    [Fact]
    public void ConfirmPolicy_RiskKeywordsOnlyDangerVerbs()
    {
        Assert.True(ConfirmPolicy.MatchesRiskKeywords("delete_record"));
        Assert.True(ConfirmPolicy.MatchesRiskKeywords("RUN_SHELL"));
        Assert.False(ConfirmPolicy.MatchesRiskKeywords("write_notes"));
        Assert.False(ConfirmPolicy.MatchesRiskKeywords("read_file"));
        Assert.False(ConfirmPolicy.MatchesRiskKeywords(null));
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

/// <summary>审计：无参数明文/凭据，写失败不影响调用。</summary>
public sealed class McpAuditLogTests
{
    [Fact]
    public void Append_WritesJsonLine_WithoutSecrets()
    {
        var fixture = new McpTestFixture();
        try
        {
            McpAuditLog.Append(
                fixture.Root,
                "fs",
                "read_file",
                DateTimeOffset.UtcNow,
                12,
                true,
                null
            );
            string path = McpAuditLog.ResolvePath(fixture.Root);
            Assert.True(File.Exists(path));
            string[] lines = File.ReadAllLines(path);
            Assert.Single(lines);
            Assert.Contains("\"serverId\":\"fs\"", lines[0]);
            Assert.Contains("\"tool\":\"read_file\"", lines[0]);
            Assert.Contains("\"success\":true", lines[0]);
        }
        finally { }
    }

    [Fact]
    public void Append_WriteFailure_DoesNotThrow()
    {
        // 数据根指向一个非法路径（文件占位），写失败只吞掉不抛。
        var fixture = new McpTestFixture();
        try
        {
            string blocker = Path.Combine(fixture.Root, "blocker");
            File.WriteAllText(blocker, "x");
            // 让 config/mcp 目录创建失败：在 blocker 下再建子目录会抛。
            var ex = Record.Exception(
                () =>
                    McpAuditLog.Append(
                        Path.Combine(blocker, "sub"),
                        "fs",
                        "t",
                        DateTimeOffset.UtcNow,
                        1,
                        false,
                        "X"
                    )
            );
            Assert.Null(ex);
        }
        finally { }
    }
}

/// <summary>协议客户端 P2 方法：resources/prompts 发现与读取、capability 降级。</summary>
public sealed class McpResourcesPromptsTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void SupportsCapability_ReflectsServerCapabilities()
    {
        var transport = new FakeMcpTransport(
            (_, _) => El("{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{\"resources\":{}}}")
        );
        var client = new McpProtocolClient(transport, "fs");

        Assert.False(client.SupportsCapability("resources"));
        client.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(client.SupportsCapability("resources"));
        Assert.False(client.SupportsCapability("prompts"));
    }

    [Fact]
    public async Task ListResources_ParsesItems()
    {
        var transport = new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.ResourcesList
                    ? El(
                        "{\"resources\":[{\"uri\":\"file:///a\",\"name\":\"A\",\"description\":\"desc\",\"mimeType\":\"text/plain\"}]}"
                    )
                    : El("{}")
        );
        var client = new McpProtocolClient(transport, "fs");

        var resources = await client.ListResourcesAsync(CancellationToken.None);

        Assert.Single(resources);
        Assert.Equal("file:///a", resources[0].Uri);
        Assert.Equal("A", resources[0].Name);
        Assert.Equal("text/plain", resources[0].MimeType);
    }

    [Fact]
    public async Task ReadResource_FoldsTextAndFlagsBlob()
    {
        var transport = new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.ResourcesRead
                    ? El("{\"contents\":[{\"uri\":\"file:///a\",\"text\":\"hello\"}]}")
                    : El("{}")
        );
        var client = new McpProtocolClient(transport, "fs");

        var result = await client.ReadResourceAsync("file:///a", CancellationToken.None);

        Assert.Equal("hello", result.Text);
        Assert.False(result.HasBlob);
    }

    [Fact]
    public async Task ListPromptsAndGet_FoldsMessages()
    {
        var transport = new FakeMcpTransport(
            (method, _) =>
                method switch
                {
                    McpProtocolClient.Methods.PromptsList
                        => El(
                            "{\"prompts\":[{\"name\":\"greet\",\"description\":\"d\",\"arguments\":[{\"name\":\"who\"}]}]}"
                        ),
                    McpProtocolClient.Methods.PromptsGet
                        => El("{\"messages\":[{\"role\":\"user\",\"content\":{\"text\":\"hi\"}}]}"),
                    _ => El("{}"),
                }
        );
        var client = new McpProtocolClient(transport, "fs");

        var prompts = await client.ListPromptsAsync(CancellationToken.None);
        Assert.Single(prompts);
        Assert.Equal("greet", prompts[0].Name);
        Assert.Contains("who", prompts[0].Arguments);

        var got = await client.GetPromptAsync(
            "greet",
            El("{\"who\":\"bob\"}"),
            CancellationToken.None
        );
        Assert.Contains("[user] hi", got.Text);
    }
}
