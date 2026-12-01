using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>
/// stdio 传输：以用户显式配置的受信任进程为对端，走 newline-delimited JSON 帧。
/// 只管字节通道（发消息、收消息、断开），不懂 MCP 语义。
/// stderr 单独读取并脱敏记日志，绝不混入协议数据。
/// </summary>
public sealed class StdioTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly PendingRequestSet _pending;
    private readonly McpNotificationHub _notifications = new();
    private readonly object _writeLock = new();
    private readonly string _serverId;

    private Process? _process;
    private CancellationTokenSource? _stderrCts;
    private int _nextRequestId;
    private bool _opened;
    private bool _disposed;

    public StdioTransport(McpServerConfig config, string? serverId = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serverId = string.IsNullOrWhiteSpace(serverId) ? config.Id : serverId!;
        _pending = new PendingRequestSet(_serverId);
    }

    public IObservable<JsonElement> Notifications => _notifications;

    public bool HasExited => _process?.HasExited ?? true;

    public Task OpenAsync(CancellationToken ct)
    {
        if (_opened)
        {
            return Task.CompletedTask;
        }

        var psi = new ProcessStartInfo
        {
            FileName = ResolveCommand(_config.Command),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };

        foreach (var arg in _config.Args ?? Array.Empty<string>())
        {
            psi.ArgumentList.Add(arg ?? string.Empty);
        }

        // 凭据解密后注入环境变量；明文不写日志、不进 argv。
        foreach (var credential in _config.Env ?? Array.Empty<McpCredential>())
        {
            if (string.IsNullOrWhiteSpace(credential.Key))
            {
                continue;
            }

            string plain = Infrastructure.Storage.SecretProtector.Unprotect(credential.Encrypted);
            if (string.IsNullOrEmpty(plain))
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的环境凭据 '{credential.Key}' 无法解密（可能来自其它机器），已跳过。"
                );
                continue;
            }

            psi.Environment[credential.Key] = plain;
        }

        _process = new Process { StartInfo = psi };
        try
        {
            if (!_process.Start())
            {
                throw new McpTransportException($"MCP server '{_serverId}' 的进程启动失败。");
            }
        }
        catch (Exception ex)
        {
            _process.Dispose();
            _process = null;
            throw new McpTransportException($"MCP server '{_serverId}' 的进程启动失败：{ex.Message}", ex);
        }

        _opened = true;
        _stderrCts = new CancellationTokenSource();
        var process = _process;
        _ = Task.Run(() => ReadStandardErrorLoopAsync(process, _stderrCts.Token));
        _ = Task.Run(ReadStandardOutputLoopAsync);
        return Task.CompletedTask;
    }

    public async Task<JsonElement> SendRequestAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct
    )
    {
        EnsureOpen();
        int id = Interlocked.Increment(ref _nextRequestId);
        var tcs = _pending.Add(id);
        using var registration = ct.Register(
            () =>
                _pending.TryFail(
                    id,
                    new McpTransportException($"MCP server '{_serverId}' 的请求 '{method}' 已被取消。")
                )
        );

        WriteFrame(BuildFrame(method, parameters, id));
        return await tcs.Task.ConfigureAwait(false);
    }

    public Task SendNotificationAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        EnsureOpen();
        WriteFrame(BuildFrame(method, parameters, null));
        return Task.CompletedTask;
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        _pending.Break();
        CancelBackgroundLoops();

        var process = _process;
        if (process != null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 进程已退出或无权限，忽略。
            }
        }

        await DisposeProcessAsync(process, ct).ConfigureAwait(false);
        _process = null;
        _opened = false;
        _notifications.Complete();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pending.CancelAll();
        CancelBackgroundLoops();
        await DisposeProcessAsync(_process, CancellationToken.None).ConfigureAwait(false);
        _process = null;
        _notifications.Complete();
        _stderrCts?.Dispose();
        _stderrCts = null;
    }

    private void CancelBackgroundLoops()
    {
        try
        {
            _stderrCts?.Cancel();
        }
        catch
        {
            // 忽略取消异常。
        }
    }

    private static async Task DisposeProcessAsync(Process? process, CancellationToken ct)
    {
        if (process == null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // best effort。
        }

        process.Dispose();
    }

    private Dictionary<string, object?> BuildFrame(string method, JsonElement? parameters, int? id)
    {
        var frame = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (id.HasValue)
        {
            frame["id"] = id.Value;
        }

        if (parameters.HasValue)
        {
            frame["params"] = parameters.Value.Clone();
        }

        return frame;
    }

    private void WriteFrame(object frame)
    {
        string line = McpJsonRpcFrameCodec.Encode(frame);
        var process = _process;
        if (process == null)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的通道未打开。");
        }

        try
        {
            lock (_writeLock)
            {
                process.StandardInput.WriteLine(line);
                process.StandardInput.Flush();
            }
        }
        catch (Exception ex)
        {
            _pending.Break();
            throw new McpTransportException($"MCP server '{_serverId}' 的写入失败：{ex.Message}", ex);
        }
    }

    private async Task ReadStandardOutputLoopAsync()
    {
        var process = _process;
        if (process == null)
        {
            return;
        }

        try
        {
            string? line;
            while (
                (line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null
            )
            {
                var frame = McpJsonRpcFrameCodec.Decode(line);
                if (frame == null)
                {
                    HaloLogger.App.Warn($"MCP server '{_serverId}' 输出了无法解析的行，已跳过。");
                    continue;
                }

                if (McpJsonRpcFrameCodec.TryGetId(frame.Value, out int id))
                {
                    if (McpJsonRpcFrameCodec.TryGetError(frame.Value, out int code, out string msg))
                    {
                        _pending.TryFail(id, new McpProtocolException(code, msg));
                    }
                    else
                    {
                        var result = McpJsonRpcFrameCodec.TryGetResult(frame.Value);
                        if (result.HasValue)
                        {
                            _pending.TryComplete(id, result.Value);
                        }
                    }
                }
                else
                {
                    _notifications.Publish(frame.Value);
                }
            }
        }
        catch (Exception ex)
        {
            // 读取异常同样视为通道断开。
            HaloLogger.App.Warn(
                $"MCP server '{_serverId}' 的读取中断：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
        finally
        {
            _pending.Break();
            _notifications.Complete();
        }
    }

    private async Task ReadStandardErrorLoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            string? line;
            while (
                (line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) != null
            )
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                HaloLogger.App.Info($"[MCP:{_serverId}] {HaloLogger.MaskSensitiveText(line)}");
            }
        }
        catch
        {
            // stderr 读取失败不影响协议通道。
        }
    }

    private void EnsureOpen()
    {
        if (!_opened || _process == null)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的连接尚未打开。");
        }
    }

    private static string ResolveCommand(string? command)
    {
        string raw = (command ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            throw new McpTransportException("MCP server 的 command 为空。");
        }

        return raw;
    }
}
