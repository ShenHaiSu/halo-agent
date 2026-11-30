using System;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>桥方法分派：成功信封、未找到、参数非法、权限拒绝、超时、异常映射（分册 07 §4）。</summary>
public sealed class PluginMethodDispatchTests
{
    private const string EchoSchema =
        "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"],\"additionalProperties\":false}";

    private static PluginMethodRegistry RegistryWith(IPluginExecutor executor)
    {
        var registry = new PluginMethodRegistry();
        registry.Register(
            "demo.echo",
            "demo",
            new PluginMethodDeclaration("echo", EchoSchema, null),
            executor
        );
        return registry;
    }

    [Fact]
    public async Task ResolveAndInvoke_Success()
    {
        var dispatcher = new PluginMethodDispatcher(RegistryWith(new StubPluginExecutor()));
        var result = await dispatcher.InvokeAsync("demo.echo", "{\"text\":\"hi\"}");

        Assert.True(result.Ok);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, result.Data.ValueKind);
    }

    [Fact]
    public async Task UnknownMethod_ReturnsNotFound()
    {
        var dispatcher = new PluginMethodDispatcher(RegistryWith(new StubPluginExecutor()));
        var result = await dispatcher.InvokeAsync("demo.missing", "{}");

        Assert.False(result.Ok);
        Assert.Equal("PLUGIN_METHOD_NOT_FOUND", result.ErrorCode);
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData("demo.echo", "")]
    [InlineData("demo.echo", "{}")] // 缺少 required text
    public async Task InvalidArgs_ReturnsInvalidArgs(string method, string args)
    {
        var dispatcher = new PluginMethodDispatcher(RegistryWith(new StubPluginExecutor()));
        var result = await dispatcher.InvokeAsync(method, args);

        Assert.False(result.Ok);
        Assert.Equal("INVALID_ARGS", result.ErrorCode);
    }

    [Fact]
    public async Task PermissionGuardDeny_ReturnsPermissionDenied()
    {
        var registry = RegistryWith(new StubPluginExecutor());
        var dispatcher = new PluginMethodDispatcher(
            registry,
            permissionGuard: _ => "缺少 network.outbound 权限"
        );
        var result = await dispatcher.InvokeAsync("demo.echo", "{\"text\":\"hi\"}");

        Assert.False(result.Ok);
        Assert.Equal("PLUGIN_PERMISSION_DENIED", result.ErrorCode);
    }

    [Fact]
    public async Task ExecutorFailure_PropagatesCode()
    {
        var failing = new StubPluginExecutor
        {
            Handler = (_, _, _, _) => PluginExecResult.Fail("PLUGIN_EXEC_ERROR", "插件命令退出码 2"),
        };
        var dispatcher = new PluginMethodDispatcher(RegistryWith(failing));
        var result = await dispatcher.InvokeAsync("demo.echo", "{\"text\":\"hi\"}");

        Assert.False(result.Ok);
        Assert.Equal("PLUGIN_EXEC_ERROR", result.ErrorCode);
    }

    [Fact]
    public async Task Timeout_ReturnsTimeout()
    {
        var slow = new StubPluginExecutor
        {
            Handler = (_, _, _, ct) =>
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                ct.ThrowIfCancellationRequested();
                return PluginExecResult.Ok("{}");
            },
        };
        var dispatcher = new PluginMethodDispatcher(RegistryWith(slow), defaultTimeoutMs: 50);
        var result = await dispatcher.InvokeAsync("demo.echo", "{\"text\":\"hi\"}");

        Assert.False(result.Ok);
        Assert.Equal("PLUGIN_TIMEOUT", result.ErrorCode);
    }

    [Fact]
    public async Task UnboundExecutor_ReturnsExecError()
    {
        var registry = new PluginMethodRegistry();
        registry.Register(
            "demo.echo",
            "demo",
            new PluginMethodDeclaration("echo", EchoSchema, null)
        );
        var dispatcher = new PluginMethodDispatcher(registry);
        var result = await dispatcher.InvokeAsync("demo.echo", "{\"text\":\"hi\"}");

        Assert.False(result.Ok);
        Assert.Equal("PLUGIN_EXEC_ERROR", result.ErrorCode);
    }
}
