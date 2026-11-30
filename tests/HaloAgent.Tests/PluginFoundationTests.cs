using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Hooks;
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>动态 Schema 注册/反注册/四步校验（覆盖分册 06 契约）。</summary>
public sealed class PluginDynamicSchemaTests
{
    private const string EchoSchema =
        "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"},\"count\":{\"type\":\"integer\",\"minimum\":1}},\"required\":[\"text\"],\"additionalProperties\":false}";

    [Fact]
    public void RegisterThenValidate_UsesDynamicSchema()
    {
        const string name = "plugin_test_echo";
        ToolCallValidator.RegisterDynamicSchema(name, EchoSchema);
        try
        {
            var ok = ToolCallValidator.Validate(name, "{\"text\":\"hi\"}", closedWorld: true);
            Assert.True(ok.Success);

            var missing = ToolCallValidator.Validate(name, "{}", closedWorld: true);
            Assert.False(missing.Success);
            Assert.Equal("MISSING_REQUIRED_PARAM", missing.Code);

            var badType = ToolCallValidator.Validate(name, "{\"text\":123}", closedWorld: true);
            Assert.False(badType.Success);
            Assert.Equal("TYPE_MISMATCH", badType.Code);

            var badConstraint = ToolCallValidator.Validate(
                name,
                "{\"text\":\"hi\",\"count\":0}",
                closedWorld: true
            );
            Assert.False(badConstraint.Success);
            Assert.Equal("CONSTRAINT_VIOLATION", badConstraint.Code);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema(name);
        }
    }

    [Fact]
    public void Unregister_RestoresUnknownTool()
    {
        const string name = "plugin_test_gone";
        ToolCallValidator.RegisterDynamicSchema(name, EchoSchema);
        ToolCallValidator.UnregisterDynamicSchema(name);
        var r = ToolCallValidator.Validate(name, "{\"text\":\"hi\"}", closedWorld: true);
        Assert.False(r.Success);
        Assert.Equal("UNKNOWN_TOOL", r.Code);
        // 幂等：重复反注册不抛。
        ToolCallValidator.UnregisterDynamicSchema(name);
    }

    [Fact]
    public void BadSchema_ThrowsAndDoesNotRegister()
    {
        const string name = "plugin_test_bad";
        Assert.Throws<PluginSchemaException>(
            () => ToolCallValidator.RegisterDynamicSchema(name, "[]")
        );
        var r = ToolCallValidator.Validate(name, "{}", closedWorld: true);
        Assert.Equal("UNKNOWN_TOOL", r.Code);
    }

    [Fact]
    public void StaticTableWins_OverDynamicSameName()
    {
        // read_file 静态表要求 file_path；动态同名 schema 要求 text。静态表优先。
        ToolCallValidator.RegisterDynamicSchema("read_file", EchoSchema);
        try
        {
            var r = ToolCallValidator.Validate("read_file", "{\"text\":\"hi\"}", closedWorld: true);
            Assert.False(r.Success);
            Assert.Equal("MISSING_REQUIRED_PARAM", r.Code);
        }
        finally
        {
            // 仅清理动态表，不破坏内置（静态表本就不受影响）。
            ToolCallValidator.UnregisterDynamicSchema("read_file");
        }
    }

    [Fact]
    public void ConcurrentRegisterValidate_IsSafe()
    {
        Parallel.For(
            0,
            64,
            i =>
            {
                string name = $"plugin_concurrent_{i}";
                ToolCallValidator.RegisterDynamicSchema(name, EchoSchema);
                var r = ToolCallValidator.Validate(name, "{\"text\":\"x\"}", closedWorld: true);
                Assert.True(r.Success);
                ToolCallValidator.UnregisterDynamicSchema(name);
            }
        );
    }
}

/// <summary>ToolRegistry.Unregister 与 Register 对称、共用锁、内置不受影响。</summary>
public sealed class PluginRegistryUnregisterTests
{
    [Fact]
    public void Unregister_RemovesHandlerAndIsIdempotent()
    {
        var reg = new ToolRegistry();
        var handler = new StubTool("plugin_test_removable");
        reg.Register(handler);
        Assert.Contains("plugin_test_removable", reg.ToolNames);
        Assert.True(reg.Unregister("plugin_test_removable"));
        Assert.DoesNotContain("plugin_test_removable", reg.ToolNames);
        Assert.False(reg.Unregister("plugin_test_removable"));
    }

    [Fact]
    public void Unregister_DoesNotAffectBuiltIns()
    {
        var reg = new ToolRegistry();
        // 不存在的插件名反注册返回 false（幂等静默），且不影响内置工具。
        Assert.False(reg.Unregister("plugin_nonexistent"));
        Assert.Contains("read_file", reg.ToolNames);
        Assert.Contains("write_file", reg.ToolNames);
    }

    private sealed class StubTool : IToolHandler
    {
        public StubTool(string name) => Name = name;

        public string Name { get; }
        public string Description => "stub";

        public ToolDefinition GetDefinition() =>
            new(Name, Description, "{\"type\":\"object\",\"properties\":{}}");

        public Task<ToolResult> ExecuteAsync(
            ToolCallDto call,
            ToolContext context,
            CancellationToken ct = default
        ) => Task.FromResult(ToolResult.Ok("ok"));
    }
}

/// <summary>钩子接入：默认透传、Before Block、After 改写、顺序固定。</summary>
public sealed class PluginHookPipelineTests
{
    private static ToolContext Ctx() =>
        new()
        {
            WorkspaceRoot = System.IO.Path.GetTempPath(),
            DataRoot = System.IO.Path.GetTempPath(),
            WorkspaceId = "ws",
            SessionId = "ss",
        };

    [Fact]
    public async Task DefaultPassThrough_DoesNotChangeResult()
    {
        var reg = new ToolRegistry();
        var r = await reg.DispatchAsync(new ToolCallDto("c1", "no_such_hook_tool", "{}"), Ctx());
        Assert.False(r.Success);
        Assert.Equal("UNKNOWN_TOOL", r.ErrorCode);
    }

    [Fact]
    public async Task BeforeBlock_ReturnsToolBlocked_AndSkipsHandler()
    {
        var hook = new BlockingHook();
        var reg = new ToolRegistry(toolHook: hook);
        // ask_user 静态 schema 必填为空（{} 校验通过），确保走到 Hook.Before 才被拦截。
        var r = await reg.DispatchAsync(new ToolCallDto("c2", "ask_user", "{}"), Ctx());
        Assert.False(r.Success);
        Assert.Equal("TOOL_BLOCKED", r.ErrorCode);
        Assert.True(hook.BeforeCalled);
        Assert.False(hook.AfterCalled);
    }

    [Fact]
    public async Task AfterHook_CanRewriteResult()
    {
        const string name = "plugin_after_rewrite";
        ToolCallValidator.RegisterDynamicSchema(
            name,
            "{\"type\":\"object\",\"properties\":{},\"required\":[]}"
        );
        try
        {
            var hook = new RewritingHook();
            var reg = new ToolRegistry(registerBuiltIns: false, toolHook: hook);
            reg.Register(new EchoTool(name));
            var r = await reg.DispatchAsync(new ToolCallDto("c3", name, "{}"), Ctx());
            Assert.True(hook.AfterCalled);
            Assert.True(r.Success);
            Assert.Equal("rewritten", r.Output);
        }
        finally
        {
            ToolCallValidator.UnregisterDynamicSchema(name);
        }
    }

    private sealed class EchoTool : IToolHandler
    {
        public EchoTool(string name) => Name = name;

        public string Name { get; }
        public string Description => "echo";

        public ToolDefinition GetDefinition() =>
            new(Name, Description, "{\"type\":\"object\",\"properties\":{}}");

        public Task<ToolResult> ExecuteAsync(
            ToolCallDto call,
            ToolContext context,
            CancellationToken ct = default
        ) => Task.FromResult(ToolResult.Ok("original"));
    }

    private sealed class BlockingHook : IToolHook
    {
        public bool BeforeCalled { get; private set; }
        public bool AfterCalled { get; private set; }

        public Task<ToolHookDecision> BeforeAsync(
            ToolCallDto call,
            string normalizedArgsJson,
            ToolContext ctx,
            CancellationToken ct
        )
        {
            BeforeCalled = true;
            return Task.FromResult(ToolHookDecision.Block("测试拦截"));
        }

        public Task<ToolResult> AfterAsync(
            ToolCallDto call,
            ToolResult result,
            ToolContext ctx,
            CancellationToken ct
        )
        {
            AfterCalled = true;
            return Task.FromResult(result);
        }
    }

    private sealed class RewritingHook : IToolHook
    {
        public bool AfterCalled { get; private set; }

        public Task<ToolHookDecision> BeforeAsync(
            ToolCallDto call,
            string normalizedArgsJson,
            ToolContext ctx,
            CancellationToken ct
        ) => Task.FromResult(ToolHookDecision.Proceed());

        public Task<ToolResult> AfterAsync(
            ToolCallDto call,
            ToolResult result,
            ToolContext ctx,
            CancellationToken ct
        )
        {
            AfterCalled = true;
            return Task.FromResult(ToolResult.Ok("rewritten"));
        }
    }
}

/// <summary>清单解析：合法/非法 id、坏 JSON、版本比较、权限、能力上限、minHostVersion 拒绝。</summary>
public sealed class PluginManifestTests
{
    private const string ValidJson =
        "{\"id\":\"hello-world\",\"name\":\"Hello World\",\"version\":\"0.1.0\","
        + "\"capabilities\":{\"tools\":[{\"name\":\"echo\",\"description\":\"回显\",\"parametersJson\":\"{\\\"type\\\":\\\"object\\\",\\\"properties\\\":{\\\"text\\\":{\\\"type\\\":\\\"string\\\"}},\\\"required\\\":[\\\"text\\\"]}\",\"exposure\":\"hidden\"}]},"
        + "\"permissions\":[\"workspace.read\",\"network.outbound\"]}";

    [Fact]
    public void ValidManifest_Parses()
    {
        Assert.True(PluginManifestParser.TryParse(ValidJson, out var m, out var error, "0.6.10"));
        Assert.NotNull(m);
        Assert.Equal("hello-world", m!.Id);
        Assert.Null(error);
        Assert.Single(m.Capabilities.Tools);
        Assert.Equal("echo", m.Capabilities.Tools[0].Name);
    }

    [Theory]
    [InlineData("{\"id\":\"Bad_ID\",\"name\":\"x\",\"version\":\"1.0.0\",\"capabilities\":{}}")]
    [InlineData("{\"id\":\"a\",\"name\":\"x\",\"version\":\"1.0.0\",\"capabilities\":{}}")]
    [InlineData("{\"id\":\"ok-id\",\"name\":\"x\",\"version\":\"1.0\",\"capabilities\":{}}")]
    [InlineData("not json")]
    public void InvalidManifest_Rejected(string json)
    {
        Assert.False(PluginManifestParser.TryParse(json, out var m, out var error, "0.6.10"));
        Assert.Null(m);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void MinHostVersionTooHigh_Rejected()
    {
        var json =
            "{\"id\":\"future\",\"name\":\"x\",\"version\":\"1.0.0\",\"minHostVersion\":\"99.0.0\",\"capabilities\":{}}";
        Assert.False(PluginManifestParser.TryParse(json, out _, out var error, "0.6.10"));
        Assert.Contains("宿主", error);
    }

    [Fact]
    public void BadToolCapability_SkippedButPluginValid()
    {
        var json =
            "{\"id\":\"mixed\",\"name\":\"x\",\"version\":\"1.0.0\","
            + "\"capabilities\":{\"tools\":["
            + "{\"name\":\"bad\",\"parametersJson\":\"[]\"},"
            + "{\"name\":\"good\",\"parametersJson\":\"{\\\"type\\\":\\\"object\\\",\\\"properties\\\":{}}\"}]}}";
        Assert.True(PluginManifestParser.TryParse(json, out var m, out _, "0.6.10"));
        Assert.Single(m!.Capabilities.Tools);
        Assert.Equal("good", m.Capabilities.Tools[0].Name);
    }

    [Fact]
    public void NormalizeSegment_AndToolName()
    {
        Assert.Equal("plugin_hello-world_echo", PluginNaming.ToolName("Hello-World", "Echo"));
        Assert.Equal("plugin_a_b_c", PluginNaming.ToolName("a", "b!c"));
        Assert.Equal("hello-world.hello", PluginNaming.MethodName("Hello-World", "Hello"));
        Assert.Equal(
            "a_2",
            PluginNaming.EnsureUnique("a", new HashSet<string> { "a" }, StringComparer.Ordinal)
        );
    }
}
