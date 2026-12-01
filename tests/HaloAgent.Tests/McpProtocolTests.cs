using System.Text.Json;
using Host.Desktop.Mcp;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 帧编解码：newline-delimited 编解码、id 关联、坏帧跳过、错误段解析。
/// </summary>
public sealed class McpJsonRpcFramingTests
{
    [Fact]
    public void EncodeThenDecode_RoundTripsFrame()
    {
        var frame = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 7,
            ["method"] = "tools/list",
        };

        string line = McpJsonRpcFrameCodec.Encode(frame);
        var decoded = McpJsonRpcFrameCodec.Decode(line);

        Assert.NotNull(decoded);
        Assert.True(McpJsonRpcFrameCodec.TryGetId(decoded.Value, out int id));
        Assert.Equal(7, id);
        Assert.False(McpJsonRpcFrameCodec.TryGetError(decoded.Value, out _, out _));
    }

    [Fact]
    public void Decode_BadLine_ReturnsNull()
    {
        Assert.Null(McpJsonRpcFrameCodec.Decode("not-json"));
        Assert.Null(McpJsonRpcFrameCodec.Decode("   "));
        Assert.Null(
            McpJsonRpcFrameCodec.Decode(new string('x', McpJsonRpcFrameCodec.MaxFrameChars + 1))
        );
    }

    [Fact]
    public void TryGetId_NotificationHasNoId()
    {
        var frame = McpJsonRpcFrameCodec.Decode(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\"}"
        );
        Assert.NotNull(frame);
        Assert.False(McpJsonRpcFrameCodec.TryGetId(frame.Value, out _));
    }

    [Fact]
    public void TryGetError_ReadsCodeAndMessage()
    {
        var frame = McpJsonRpcFrameCodec.Decode(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"error\":{\"code\":-32601,\"message\":\"method not found\"}}"
        );

        Assert.NotNull(frame);
        Assert.True(McpJsonRpcFrameCodec.TryGetError(frame.Value, out int code, out string msg));
        Assert.Equal(-32601, code);
        Assert.Equal("method not found", msg);
    }

    [Fact]
    public void TryGetResult_ReturnsResultSegment()
    {
        var frame = McpJsonRpcFrameCodec.Decode(
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{\"ok\":true}}"
        );
        var result = McpJsonRpcFrameCodec.TryGetResult(frame!.Value);

        Assert.NotNull(result);
        Assert.True(result.Value.TryGetProperty("ok", out var ok));
        Assert.Equal(JsonValueKind.True, ok.ValueKind);
    }
}

/// <summary>
/// 协议客户端：握手版本协商、tools/list 分页与上限、错误映射、ping。
/// 用假传输注入，不启真实进程。
/// </summary>
public sealed class McpProtocolClientTests
{
    private static JsonElement El(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Initialize_UsesServerProtocolVersionAndSendsInitialized()
    {
        var transport = new FakeMcpTransport(
            (method, _) =>
                method == McpProtocolClient.Methods.Initialize
                    ? El("{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{\"tools\":{}}}")
                    : El("{}")
        );

        var client = new McpProtocolClient(transport, "fs");
        await client.InitializeAsync(CancellationToken.None);

        Assert.Equal("2025-03-26", client.ProtocolVersion);
        Assert.NotNull(client.ServerCapabilities);
        Assert.Contains(transport.Sent, m => m.Method == McpProtocolClient.Methods.Initialize);
        Assert.Contains(transport.Sent, m => m.Method == McpProtocolClient.Methods.Initialized);
    }

    [Fact]
    public async Task Initialize_KeepsPreferredVersionWhenServerOmitsIt()
    {
        var transport = new FakeMcpTransport((_, _) => El("{\"capabilities\":{}}"));
        var client = new McpProtocolClient(transport, "fs");

        await client.InitializeAsync(CancellationToken.None);

        Assert.Equal(McpProtocolClient.PreferredProtocolVersion, client.ProtocolVersion);
    }

    [Fact]
    public async Task ListTools_FollowsPagingAndStopsAtLimit()
    {
        var page = 0;
        var transport = new FakeMcpTransport(
            (method, _) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                page++;
                return page == 1
                    ? El(
                        "{\"tools\":[{\"name\":\"a\",\"description\":\"da\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}],\"nextCursor\":\"c2\"}"
                    )
                    : El(
                        "{\"tools\":[{\"name\":\"b\",\"description\":\"db\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}]}"
                    );
            }
        );

        var client = new McpProtocolClient(transport, "fs");
        var tools = await client.ListToolsAsync(CancellationToken.None);

        Assert.Equal(2, tools.Count);
        Assert.Equal("a", tools[0].Name);
        Assert.Equal("b", tools[1].Name);
    }

    [Fact]
    public async Task ListTools_StopsAtMaxToolsPerServer()
    {
        var transport = new FakeMcpTransport(
            (method, parameters) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                // 每页返回 2 个工具且始终带 nextCursor：应被上限截断。
                bool second =
                    parameters.HasValue
                    && parameters.Value.TryGetProperty("cursor", out var c)
                    && c.GetString() == "cursor";
                return El(
                    "{\"tools\":[{\"name\":\""
                        + (second ? "x" : "y")
                        + "\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}},"
                        + "{\"name\":\"z\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}],"
                        + "\"nextCursor\":\"cursor\"}"
                );
            }
        );

        var client = new McpProtocolClient(transport, "fs");
        var tools = await client.ListToolsAsync(CancellationToken.None);

        Assert.Equal(McpProtocolClient.MaxToolsPerServer, tools.Count);
    }

    [Fact]
    public async Task ListTools_PageFailureKeepsCollectedTools()
    {
        var calls = 0;
        var transport = new FakeMcpTransport(
            (method, _) =>
            {
                if (method != McpProtocolClient.Methods.ToolsList)
                {
                    return El("{}");
                }

                calls++;
                if (calls == 1)
                {
                    return El(
                        "{\"tools\":[{\"name\":\"a\",\"inputSchema\":{\"type\":\"object\",\"properties\":{}}}],\"nextCursor\":\"c2\"}"
                    );
                }

                throw new McpTransportException("通道断开");
            }
        );

        var client = new McpProtocolClient(transport, "fs");
        var tools = await client.ListToolsAsync(CancellationToken.None);

        Assert.Single(tools);
        Assert.Equal("a", tools[0].Name);
    }

    [Fact]
    public async Task CallTool_MapsContentToText()
    {
        var transport = new FakeMcpTransport(
            (_, _) => El("{\"content\":[{\"type\":\"text\",\"text\":\"hello\"}],\"isError\":false}")
        );
        var client = new McpProtocolClient(transport, "fs");

        var result = await client.CallToolAsync(
            "echo",
            El("{\"text\":\"hello\"}"),
            CancellationToken.None
        );

        Assert.False(result.IsError);
        Assert.Equal("hello", result.Text);
    }

    [Fact]
    public async Task CallTool_IsErrorMapsToFailureText()
    {
        var transport = new FakeMcpTransport(
            (_, _) =>
                El(
                    "{\"content\":[{\"type\":\"text\",\"text\":\"file not found\"}],\"isError\":true}"
                )
        );
        var client = new McpProtocolClient(transport, "fs");

        var result = await client.CallToolAsync(
            "read_file",
            El("{\"path\":\"nope\"}"),
            CancellationToken.None
        );

        Assert.True(result.IsError);
        Assert.Equal("file not found", result.Text);
    }

    [Fact]
    public async Task Ping_ReturnsFalseWhenTransportThrows()
    {
        var transport = new FakeMcpTransport((_, _) => throw new McpTransportException("断开"));
        var client = new McpProtocolClient(transport, "fs");

        Assert.False(await client.PingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProtocolError_KeepsOriginalCode()
    {
        var transport = new FakeMcpTransport(
            (_, _) => throw new McpProtocolException(-32601, "method not found")
        );
        var client = new McpProtocolClient(transport, "fs");

        var ex = await Assert.ThrowsAsync<McpProtocolException>(
            () => client.CallToolAsync("x", El("{}"), CancellationToken.None)
        );
        Assert.Equal(-32601, ex.Code);
    }
}

/// <summary>
/// 工具适配器：名称归一、Exposure=Hidden、CallToolResult→ToolResult、异常不抛出、路径越界拒绝。
/// </summary>
public sealed class McpToolAdapterTests
{
    private static McpToolAdapter Build(
        StubProtocolInvoker invoker,
        string name = "mcp_fs_read_file",
        Func<bool>? healthy = null
    ) =>
        new(
            name,
            "fs",
            "FileSystem",
            "read_file",
            "read a file",
            "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}",
            invoker,
            healthy
        );

    [Fact]
    public void NameNormalization_LowersAndReplacesAndTruncates()
    {
        Assert.Equal("mcp_fs_read_file", McpNaming.ToolName("fs", "read/file"));
        Assert.Equal("mcp_fs_a_b", McpNaming.ToolName("FS", "A B"));
        Assert.Equal(48, McpNaming.NormalizeSegment(new string('Q', 80)).Length);
    }

    [Fact]
    public void EnsureUnique_AppendsSuffixOnCollision()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mcp_fs_read_file" };
        Assert.Equal(
            "mcp_fs_read_file_2",
            McpNaming.EnsureUnique("mcp_fs_read_file", used, StringComparer.OrdinalIgnoreCase)
        );
    }

    [Fact]
    public void GetDefinition_IsHiddenAndMcpCategory()
    {
        var def = Build(new StubProtocolInvoker()).GetDefinition();

        Assert.Equal(ToolExposure.Hidden, def.Exposure);
        Assert.Equal("mcp", def.Category);
        Assert.StartsWith("[MCP:FileSystem]", def.Description);
    }

    [Fact]
    public async Task Execute_SuccessMapsToOk()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) => new CallToolResult { Text = "body" },
        };
        var tool = Build(invoker);

        var result = await tool.ExecuteAsync(
            new ToolCallDto("c1", tool.Name, "{\"path\":\"a.txt\"}"),
            new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
        );

        Assert.True(result.Success);
        Assert.Equal("body", result.Output);
        Assert.Equal("read_file", invoker.Calls[0].RemoteName);
    }

    [Fact]
    public async Task Execute_IsErrorMapsToToolErrorCode()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) => new CallToolResult { IsError = true, Text = "boom" },
        };

        var result = await Build(invoker)
            .ExecuteAsync(
                new ToolCallDto("c2", "mcp_fs_read_file", "{\"path\":\"a.txt\"}"),
                new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
            );

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.ToolError, result.ErrorCode);
    }

    [Fact]
    public async Task Execute_UnhealthyReturnsDisconnected()
    {
        var result = await Build(new StubProtocolInvoker(), healthy: () => false)
            .ExecuteAsync(
                new ToolCallDto("c3", "mcp_fs_read_file", "{\"path\":\"a.txt\"}"),
                new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
            );

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Disconnected, result.ErrorCode);
    }

    [Fact]
    public async Task Execute_TransportExceptionMapsToTransportError()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) => throw new McpTransportException("写入失败"),
        };

        var result = await Build(invoker)
            .ExecuteAsync(
                new ToolCallDto("c4", "mcp_fs_read_file", "{\"path\":\"a.txt\"}"),
                new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
            );

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.TransportError, result.ErrorCode);
    }

    [Fact]
    public async Task Execute_ServerExitedMapsToDisconnected()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) => throw new McpServerExitedException("fs"),
        };

        var result = await Build(invoker)
            .ExecuteAsync(
                new ToolCallDto("c5", "mcp_fs_read_file", "{\"path\":\"a.txt\"}"),
                new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
            );

        Assert.False(result.Success);
        Assert.Equal(McpErrorCodes.Disconnected, result.ErrorCode);
    }

    [Fact]
    public async Task Execute_PathOutsideWorkspaceIsRejected()
    {
        var invoker = new StubProtocolInvoker();
        var root = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "mcp-ws-" + Guid.NewGuid().ToString("N")
        );
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var result = await Build(invoker)
                .ExecuteAsync(
                    new ToolCallDto("c6", "mcp_fs_read_file", "{\"path\":\"../../outside.txt\"}"),
                    new ToolContext { WorkspaceRoot = root }
                );

            Assert.False(result.Success);
            Assert.Equal(McpErrorCodes.PathOutsideWorkspace, result.ErrorCode);
            Assert.Empty(invoker.Calls);
        }
        finally
        {
            try
            {
                System.IO.Directory.Delete(root, true);
            }
            catch
            {
                // best effort
            }
        }
    }

    [Fact]
    public async Task Execute_NonPathToolIsNotBlockedByPathCheck()
    {
        var invoker = new StubProtocolInvoker
        {
            Handler = (name, args, ct) => new CallToolResult { Text = "ok" },
        };
        var tool = new McpToolAdapter(
            "mcp_gh_list_issues",
            "gh",
            "GitHub",
            "list_issues",
            "list issues",
            "{\"type\":\"object\",\"properties\":{\"state\":{\"type\":\"string\"}}}",
            invoker
        );

        var result = await tool.ExecuteAsync(
            new ToolCallDto("c7", tool.Name, "{\"state\":\"open\"}"),
            new ToolContext { WorkspaceRoot = System.IO.Path.GetTempPath() }
        );

        Assert.True(result.Success);
    }
}

/// <summary>
/// 动态 schema 协作：映射工具可被中央校验通过；反注册后回到 UNKNOWN_TOOL。
/// </summary>
public sealed class McpDynamicSchemaIntegrationTests
{
    private const string Schema =
        "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}";

    [Fact]
    public void RegisteredToolPassesValidation_ThenUnknownAfterUnregister()
    {
        const string name = "mcp_demo_echo";
        ToolCallValidator.RegisterDynamicSchema(name, Schema);
        try
        {
            var ok = ToolCallValidator.Validate(name, "{\"text\":\"hi\"}", closedWorld: true);
            Assert.True(ok.Success);

            var missing = ToolCallValidator.Validate(name, "{}", closedWorld: true);
            Assert.False(missing.Success);
            Assert.Equal(ToolCallValidator.Codes.MissingRequiredParam, missing.Code);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema(name);
        }

        var after = ToolCallValidator.Validate(name, "{\"text\":\"hi\"}", closedWorld: true);
        Assert.False(after.Success);
        Assert.Equal(ToolCallValidator.Codes.UnknownTool, after.Code);
    }

    [Fact]
    public async Task MappedToolIsDispatchableThroughPipeline()
    {
        const string name = "mcp_demo_dispatch";
        ToolCallValidator.RegisterDynamicSchema(name, Schema);
        var registry = new ToolRegistry(registerBuiltIns: false);
        var invoker = new StubProtocolInvoker
        {
            Handler = (n, a, ct) => new CallToolResult { Text = "piped" },
        };
        registry.Register(
            new McpToolAdapter(name, "demo", "Demo", "echo", "echo", Schema, invoker)
        );
        try
        {
            var result = await registry.DispatchAsync(
                new ToolCallDto("c1", name, "{\"text\":\"hi\"}"),
                new ToolContext
                {
                    WorkspaceRoot = System.IO.Path.GetTempPath(),
                    WorkspaceId = "ws",
                    SessionId = "ss",
                    DataRoot = System.IO.Path.GetTempPath(),
                }
            );

            Assert.True(result.Success);
            Assert.Equal("piped", result.Output);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema(name);
        }
    }
}
