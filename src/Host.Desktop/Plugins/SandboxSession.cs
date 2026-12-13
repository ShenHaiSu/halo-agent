using System.Collections.Concurrent;

namespace Host.Desktop.Plugins;

/// <summary>
/// 单个沙箱子进程的会话：自增 id 关联请求/响应，后台读循环分发回包；
/// 通道 EOF/坏帧即视为崩溃，唤醒所有等待方为 SandboxProcessExitedException。
/// </summary>
public sealed class SandboxSession : IAsyncDisposable
{
    private readonly string _pluginId;
    private readonly ISandboxProcessHandle _process;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<SandboxResponse>> _pending =
        new();
    private readonly object _writeLock = new();
    private int _nextId;
    private volatile bool _broken;
    private bool _disposed;

    public SandboxSession(string pluginId, ISandboxProcessHandle process)
    {
        _pluginId = pluginId;
        _process = process ?? throw new ArgumentNullException(nameof(process));
    }

    public bool IsBroken => _broken || _process.HasExited;

    public void Kill()
    {
        Break();
        _process.Kill();
    }

    public void StartReading() => _ = Task.Run(ReadLoopAsync);

    public async Task<SandboxResponse> SendAsync(
        PluginToolDeclaration declaration,
        string argsJson,
        CancellationToken ct
    )
    {
        if (_broken)
        {
            throw new SandboxProcessExitedException(_pluginId);
        }

        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<SandboxResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _pending[id] = tcs;
        try
        {
            using var registration = ct.Register(
                () => tcs.TrySetException(new OperationCanceledException(ct))
            );
            var request = new SandboxRequest(
                id,
                declaration.Name,
                declaration.Command ?? string.Empty,
                argsJson,
                declaration.ParametersJson
            );
            string frame = SandboxFrameCodec.Encode(request);
            lock (_writeLock)
            {
                _process.StandardInput.WriteLine(frame);
                _process.StandardInput.Flush();
            }
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            string? line;
            while (
                (line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null
            )
            {
                var response = SandboxFrameCodec.Decode<SandboxResponse>(line);
                if (response == null)
                {
                    continue;
                }
                if (_pending.TryGetValue(response.Id, out var tcs))
                {
                    tcs.TrySetResult(response);
                }
            }
        }
        catch (Exception ex)
        {
            // 读取异常同样视为通道断开，交由 Break 唤醒全部等待方。
            _ = ex;
        }
        finally
        {
            Break();
        }
    }

    private void Break()
    {
        _broken = true;
        foreach (var tcs in _pending.Values)
        {
            tcs.TrySetException(new SandboxProcessExitedException(_pluginId));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Break();
        await _process.DisposeAsync().ConfigureAwait(false);
    }
}
