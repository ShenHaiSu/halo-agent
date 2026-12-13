using System.Diagnostics;

namespace Host.Desktop.Plugins;

/// <summary>沙箱子进程句柄：仅暴露通道读写与生命周期，便于测试替换为内存替身。</summary>
public interface ISandboxProcessHandle : IAsyncDisposable
{
    TextWriter StandardInput { get; }
    TextReader StandardOutput { get; }
    bool HasExited { get; }
    void Kill();
}

/// <summary>生产实现：以 --plugin-host 启动同一 exe，重定向 stdin/stdout 走 JSON-RPC 帧。</summary>
public sealed class SandboxProcessHandle : ISandboxProcessHandle
{
    private readonly Process _process;
    private bool _disposed;

    public SandboxProcessHandle(string executablePath, string pluginDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments =
                $"{SandboxHost.CommandLineFlag} \"{pluginDirectory.Replace("\"", string.Empty)}\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardInputEncoding = System.Text.Encoding.UTF8,
        };
        _process = new Process { StartInfo = psi };
        if (!_process.Start())
        {
            throw new InvalidOperationException("插件沙箱子进程启动失败。");
        }
    }

    public TextWriter StandardInput => _process.StandardInput;
    public TextReader StandardOutput => _process.StandardOutput;
    public bool HasExited => _process.HasExited;

    public void Kill()
    {
        if (_disposed || _process.HasExited)
        {
            return;
        }
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程已退出或无权限，忽略。
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Kill();
        try
        {
            if (!_process.HasExited)
            {
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // best effort
        }
        _process.Dispose();
    }
}

/// <summary>进程工厂：抽象启动来源，测试注入假句柄验证崩溃/超时。</summary>
public interface ISandboxProcessFactory
{
    ISandboxProcessHandle Start(string pluginDirectory);
}

/// <summary>生产工厂：从当前进程可执行文件路径启动子进程宿主。</summary>
public sealed class SandboxProcessFactory : ISandboxProcessFactory
{
    public ISandboxProcessHandle Start(string pluginDirectory)
    {
        string exe =
            Environment.ProcessPath ?? throw new InvalidOperationException("无法定位宿主可执行文件，插件沙箱不可用。");
        return new SandboxProcessHandle(exe, pluginDirectory);
    }
}
