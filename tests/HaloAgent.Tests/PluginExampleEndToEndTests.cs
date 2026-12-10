using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Validation;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 示例插件端到端：发现 → 启用（工具+动态 schema 注册）→ 工具调用 → 停用撤销。
/// 用仓库 plugins/demo-toolbox/plugin.json 真值驱动，验证清单文件本身合法且链路贯通。
/// </summary>
public sealed class PluginExampleEndToEndTests
{
    private static string ExampleManifestPath()
    {
        // 从测试程序集目录向上找到仓库根的 plugins/demo-toolbox/plugin.json。
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "plugins", "demo-toolbox", "plugin.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return string.Empty;
    }

    [Fact]
    public async Task ExamplePlugin_DiscoverEnableCallDisable_FullChain()
    {
        var manifestPath = ExampleManifestPath();
        Assert.False(string.IsNullOrWhiteSpace(manifestPath), "示例插件 plugin.json 未找到");
        var json = File.ReadAllText(manifestPath);

        // 1) 清单本身可被真实解析器接受。
        Assert.True(
            PluginManifestParser.TryParse(json, out var manifest, out var error, "0.6.10"),
            $"示例清单解析失败：{error}"
        );
        Assert.Equal("demo-toolbox", manifest!.Id);
        Assert.Equal(2, manifest.Capabilities.Tools.Count);
        Assert.Contains(manifest.Capabilities.Tools, t => t.Name == "echo");
        Assert.Contains(manifest.Capabilities.Tools, t => t.Name == "word-count");

        // 2) 发现 → 默认停用 → 启用 → 工具+schema 成对注册。
        var root = Path.Combine(Path.GetTempPath(), "plugin-e2e-" + Guid.NewGuid().ToString("N"));
        var store = new InMemoryPluginStore();
        var events = new RecordingEventSink();
        var methods = new PluginMethodRegistry();
        var ui = new PluginUiRegistry();
        var tools = new ToolRegistry(registerBuiltIns: false);
        var registrar = new PluginCapabilityRegistrar(tools);
        var fs = new FakePluginFileSystem();
        var pluginsDir = Path.Combine(root, "plugins");
        var loader = new PluginLoader(
            store,
            fs,
            registrar,
            methods,
            ui,
            new StubExecutorFactory(),
            events,
            pluginsDir
        );

        var pluginDir = Path.Combine(pluginsDir, "demo-toolbox");
        fs.EnsureDirectory(pluginDir);
        fs.Files[Path.Combine(pluginDir, "plugin.json")] = json;

        var discovered = await loader.DiscoverAndRestoreAsync();
        Assert.Single(discovered);
        Assert.Equal(PluginStatus.Disabled, discovered[0].Status);
        Assert.DoesNotContain("plugin_demo-toolbox_echo", tools.ToolNames);

        var enabled = await loader.EnableAsync("demo-toolbox");
        Assert.True(enabled.Ok);
        const string externalName = "plugin_demo-toolbox_echo";
        Assert.Contains(externalName, tools.ToolNames);

        // 3) 工具经完整管线调用（动态 schema 命中 + 前端工具卡所需的 ToolResult 字段齐全）。
        var ctx = new ToolContext
        {
            WorkspaceRoot = root,
            WorkspaceId = "ws",
            SessionId = "ss",
            DataRoot = root,
        };
        var call = new ToolCallDto("c1", externalName, "{\"text\":\"hello\"}");
        var result = await tools.DispatchAsync(call, ctx);
        Assert.True(result.Success, $"工具调用失败：{result.Error}");
        Assert.NotEmpty(result.Output);
        Assert.True(result.DurationMs >= 0);

        // 参数缺失应被动态 schema 的四步校验拦截（与内置一致）。
        var badResult = await tools.DispatchAsync(new ToolCallDto("c2", externalName, "{}"), ctx);
        Assert.False(badResult.Success);
        Assert.Equal("MISSING_REQUIRED_PARAM", badResult.ErrorCode);

        // 4) 停用：工具 + 动态 schema 成对撤销。
        var disabled = await loader.DisableAsync("demo-toolbox");
        Assert.True(disabled.Ok);
        Assert.DoesNotContain(externalName, tools.ToolNames);
        var afterDisable = ToolCallValidator.Validate(externalName, "{\"text\":\"x\"}", true);
        Assert.Equal("UNKNOWN_TOOL", afterDisable.Code);

        loader.Dispose();
    }
}
