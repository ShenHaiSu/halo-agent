using System.Collections.Concurrent;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Plugins;

/// <summary>
/// 进程沙箱：为 sandboxed 插件维护独立子进程会话，经 stdio JSON-RPC 帧通信。
/// 崩溃检测（通道断开 → PLUGIN_HOST_CRASHED）、超时 kill、DisposeAsync 全清理；宿主与对话不受影响。
/// </summary>
public sealed class PluginSandbox : IAsyncDisposable
{
    private readonly ISandboxProcessFactory _factory;
    private readonly int _defaultTimeoutMs;
    private readonly ConcurrentDictionary<string, SandboxSession> _sessions =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public PluginSandbox(ISandboxProcessFactory factory, int defaultTimeoutMs = 30_000)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _defaultTimeoutMs = defaultTimeoutMs > 0 ? defaultTimeoutMs : 30_000;
    }

    /// <summary>在独立进程执行插件声明；崩溃/超时均转结构化结果，绝不抛出。</summary>
    public async Task<PluginExecResult> ExecuteAsync(
        string pluginId,
        string pluginDirectory,
        PluginToolDeclaration declaration,
        string argsJson,
        CancellationToken ct = default
    )
    {
        if (_disposed)
        {
            return PluginExecResult.Fail(PluginErrorCodes.HostCrashed, "插件沙箱已关闭。");
        }
        var session = GetOrStart(pluginId, pluginDirectory);
        if (session == null)
        {
            return PluginExecResult.Fail(PluginErrorCodes.ExecError, "插件沙箱进程无法启动。");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_defaultTimeoutMs));
        try
        {
            var response = await session
                .SendAsync(declaration, argsJson, timeoutCts.Token)
                .ConfigureAwait(false);
            return response.Ok
                ? PluginExecResult.Ok(response.Output)
                : PluginExecResult.Fail(
                    string.IsNullOrWhiteSpace(response.ErrorCode)
                        ? PluginErrorCodes.ExecError
                        : response.ErrorCode!,
                    response.ErrorMessage ?? "插件子进程执行失败。"
                );
        }
        catch (SandboxProcessExitedException ex)
        {
            HaloLogger.App.Warn($"插件沙箱进程退出：{HaloLogger.MaskSensitiveText(ex.Message)}");
            await RemoveSessionAsync(pluginId).ConfigureAwait(false);
            return PluginExecResult.Fail(
                PluginErrorCodes.HostCrashed,
                "插件进程已退出，请检查插件后重试（宿主与对话未受影响）。"
            );
        }
        catch (OperationCanceledException)
        {
            // 超时或无响应：kill 子进程并清会话，插件调用方拿到 TIMEOUT/CANCELLED。
            await RemoveSessionAsync(pluginId).ConfigureAwait(false);
            return PluginExecResult.Fail(
                ct.IsCancellationRequested ? PluginErrorCodes.Cancelled : PluginErrorCodes.Timeout,
                ct.IsCancellationRequested ? "插件调用已取消。" : "插件进程无响应，已终止。"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("PluginSandbox.ExecuteAsync failed", ex);
            await RemoveSessionAsync(pluginId).ConfigureAwait(false);
            return PluginExecResult.Fail(
                PluginErrorCodes.HostCrashed,
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    private SandboxSession? GetOrStart(string pluginId, string pluginDirectory)
    {
        if (_sessions.TryGetValue(pluginId, out var existing) && !existing.IsBroken)
        {
            return existing;
        }
        ISandboxProcessHandle handle;
        try
        {
            handle = _factory.Start(pluginDirectory);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"启动插件沙箱进程失败：{pluginId}", ex);
            return null;
        }
        var session = new SandboxSession(pluginId, handle);
        _sessions[pluginId] = session;
        session.StartReading();
        return session;
    }

    private async Task RemoveSessionAsync(string pluginId)
    {
        if (_sessions.TryRemove(pluginId, out var session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var id in _sessions.Keys.ToList())
        {
            await RemoveSessionAsync(id).ConfigureAwait(false);
        }
    }

    /// <summary>UI 退出路径的同步清理：kill 全部子进程，不等优雅退出。</summary>
    public void KillAll()
    {
        _disposed = true;
        foreach (var session in _sessions.Values.ToList())
        {
            session.Kill();
        }
        _sessions.Clear();
    }
}
