using Host.Desktop.Tools;

namespace Host.Desktop.Plugins;

/// <summary>
/// IPluginExecutor 的沙箱实现：不本地执行命令，经 PluginSandbox 在独立子进程执行。
/// 工具与桥方法共用同一执行抽象，升级不改适配器。
/// </summary>
public sealed class SandboxExecutor : IPluginExecutor
{
    private readonly PluginSandbox _sandbox;
    private readonly string _pluginDirectory;

    public SandboxExecutor(PluginSandbox sandbox, string pluginDirectory)
    {
        _sandbox = sandbox ?? throw new ArgumentNullException(nameof(sandbox));
        _pluginDirectory = pluginDirectory ?? string.Empty;
    }

    public Task<PluginExecResult> ExecuteAsync(
        PluginToolDeclaration declaration,
        string normalizedArgsJson,
        ToolContext context,
        CancellationToken ct
    ) =>
        _sandbox.ExecuteAsync(
            _pluginDirectory,
            _pluginDirectory,
            declaration,
            normalizedArgsJson,
            ct
        );
}
