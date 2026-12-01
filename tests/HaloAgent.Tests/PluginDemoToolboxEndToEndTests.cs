using System.Text.Json;
using Host.Desktop.Plugins;
using Host.Desktop.Tools;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 示例插件 demo-toolbox 端到端：清单真值驱动 + 工具经完整 ToolPipeline 真实执行本地脚本。
/// 若本机未检测到 Python，则跳过执行断言（脚本依赖解释器），但清单与注册链路仍被验证。
///
/// 禁止与宿主桥契约测试并行：本类会真起子进程（约 300ms），
/// 一旦与 CompactBridgeContractTests 的静态事件队列断言重叠，会让对方 10s 轮询超时。
/// 这里用 Collection 把两者串行化，而不是放宽对方的等待窗口。
/// </summary>
[Collection("HostBridgeEventQueue")]
public sealed class PluginDemoToolboxEndToEndTests
{
    private static string? FindPluginDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "plugins", "demo-toolbox", "plugin.json");
            if (File.Exists(candidate))
            {
                return Path.GetDirectoryName(candidate);
            }

            dir = dir.Parent;
        }

        return null;
    }

    /// <summary>
    /// 主动探测一次 Python（不读进程级快照，避免快照未刷新导致断言被静默跳过）。
    /// 未安装 Python 时返回 false，由调用方决定降级方式。
    /// </summary>
    private static bool PythonAvailable()
    {
        var probe = Host.Desktop.Tools.Process.CommandRunnerProbe.ProbePython();
        return probe.Found && !string.IsNullOrWhiteSpace(probe.ExePath);
    }

    /// <summary>读取并解析示例清单；解析失败直接断言失败（避免后续空引用噪声）。</summary>
    private static PluginManifest ReadManifest(string pluginDirectory)
    {
        string json = File.ReadAllText(Path.Combine(pluginDirectory, "plugin.json"));
        Assert.True(
            PluginManifestParser.TryParse(json, out var manifest, out var error, "0.6.10"),
            $"示例清单解析失败：{error}"
        );
        return manifest!;
    }

    /// <summary>从命令里取脚本相对路径（形如 "python tools/echo.py"）。</summary>
    private static string ScriptPathOf(PluginToolDeclaration declaration)
    {
        string command = declaration.Command!;
        int space = command.IndexOf(' ');
        return space > 0 ? command[(space + 1)..] : command;
    }

    [Fact]
    public void Manifest_DeclaresRealCommands_AndParses()
    {
        string? pluginDir = FindPluginDirectory();
        Assert.NotNull(pluginDir);
        var manifest = ReadManifest(pluginDir!);

        Assert.Equal("demo-toolbox", manifest.Id);
        Assert.Equal(2, manifest.Capabilities.Tools.Count);
        Assert.Single(manifest.Capabilities.BridgeMethods);

        // 每个能力都必须带可执行命令，脚本文件真实存在（否则工具只是声明式回显）。
        foreach (var tool in manifest.Capabilities.Tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Command), $"工具 {tool.Name} 缺少 command");
            Assert.True(
                File.Exists(Path.Combine(pluginDir!, ScriptPathOf(tool))),
                $"工具 {tool.Name} 的脚本不存在：{tool.Command}"
            );
        }

        var method = manifest.Capabilities.BridgeMethods[0];
        Assert.False(string.IsNullOrWhiteSpace(method.Command), "桥方法缺少 command");
        Assert.True(
            File.Exists(Path.Combine(pluginDir!, method.Command!.Split(' ')[1])),
            $"桥方法脚本不存在：{method.Command}"
        );
    }

    [Fact]
    public async Task EchoTool_ExecutesLocalScript_AndReturnsJson()
    {
        if (!PythonAvailable())
        {
            return;
        }

        string? pluginDir = FindPluginDirectory();
        Assert.NotNull(pluginDir);
        var manifest = ReadManifest(pluginDir!);

        // 用真实执行器跑工具声明，聚焦「脚本是否真的可用」。
        var executor = new TrustedPluginExecutor(pluginDir!);
        var exec = await executor.ExecuteAsync(
            manifest.Capabilities.Tools[0],
            "{\"text\":\"hi there\"}",
            new ToolContext { WorkspaceRoot = pluginDir!, DataRoot = pluginDir! },
            CancellationToken.None
        );

        Assert.True(exec.Success, $"工具执行失败：{exec.ErrorMessage}");
        using var doc = JsonDocument.Parse(exec.Output);
        Assert.Equal("echo", doc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("hi there", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal(8, doc.RootElement.GetProperty("length").GetInt32());
    }

    [Fact]
    public async Task WordCountTool_CountsMixedText()
    {
        if (!PythonAvailable())
        {
            return;
        }

        string? pluginDir = FindPluginDirectory();
        Assert.NotNull(pluginDir);
        var manifest = ReadManifest(pluginDir!);

        var executor = new TrustedPluginExecutor(pluginDir!);
        var exec = await executor.ExecuteAsync(
            manifest.Capabilities.Tools[1],
            "{\"text\":\"hello 世界  from halo\"}",
            new ToolContext { WorkspaceRoot = pluginDir!, DataRoot = pluginDir! },
            CancellationToken.None
        );

        Assert.True(exec.Success, $"工具执行失败：{exec.ErrorMessage}");
        using var doc = JsonDocument.Parse(exec.Output);
        Assert.Equal(4, doc.RootElement.GetProperty("words").GetInt32());
        Assert.Equal(19, doc.RootElement.GetProperty("chars").GetInt32());
    }

    [Fact]
    public async Task MissingRequiredArg_FailsWithStructuredError()
    {
        if (!PythonAvailable())
        {
            return;
        }

        string? pluginDir = FindPluginDirectory();
        Assert.NotNull(pluginDir);
        var manifest = ReadManifest(pluginDir!);

        var executor = new TrustedPluginExecutor(pluginDir!);
        var exec = await executor.ExecuteAsync(
            manifest.Capabilities.Tools[0],
            "{}",
            new ToolContext { WorkspaceRoot = pluginDir!, DataRoot = pluginDir! },
            CancellationToken.None
        );

        Assert.False(exec.Success);
        Assert.Equal(PluginErrorCodes.ExecError, exec.ErrorCode);
        Assert.Contains("text", exec.ErrorMessage);
    }
}
