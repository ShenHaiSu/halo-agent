using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;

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

    /// <summary>只保留最后 500 字符的诊断尾巴，凭证明文不进日志。</summary>
    private readonly StringBuilder _stderrTail = new();

    private readonly object _stderrLock = new();

    private const int MaxStderrTailChars = 500;

    /// <summary>单次调用预算覆盖（毫秒）：缺省跟随配置解析；单测可收紧以快速验证超时路径。</summary>
    internal int? CallTimeoutBudgetMsOverride { get; set; }

    public StdioTransport(McpServerConfig config, string? serverId = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serverId = string.IsNullOrWhiteSpace(serverId) ? config.Id : serverId!;
        _pending = new PendingRequestSet(_serverId);
    }

    public IObservable<JsonElement> Notifications => _notifications;

    public bool HasExited => _process?.HasExited ?? true;

    /// <summary>按请求方法解析本次超时预算：握手走连接预算，其余走调用预算。</summary>
    internal int ResolveTimeoutBudgetMs(string method) =>
        McpHttpTransportShared.ResolveTimeoutBudgetMs(_config, method, CallTimeoutBudgetMsOverride);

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

        if (IsLegacyStdioLaunch())
        {
            ApplyLegacyLaunch(psi);
        }
        else
        {
            ApplyIsolatedLaunch(psi);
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

    /// <summary>旧直拼分支保留一周：环境变量为 1 时回滚到隔离前行为，便于线上回退。</summary>
    private static bool IsLegacyStdioLaunch() =>
        string.Equals(
            System.Environment.GetEnvironmentVariable("USE_LEGACY_STDIO"),
            "1",
            System.StringComparison.Ordinal
        );

    /// <summary>旧分支：可执行名直拼、参数直传、凭据直接追加到继承环境。</summary>
    private void ApplyLegacyLaunch(ProcessStartInfo psi)
    {
        psi.FileName = ResolveCommand(_config.Command);
        foreach (string arg in _config.Args ?? System.Array.Empty<string>())
        {
            psi.ArgumentList.Add(arg ?? string.Empty);
        }

        foreach (var pair in DecryptSecrets())
        {
            psi.Environment[pair.Key] = pair.Value;
        }
    }

    /// <summary>隔离分支：启动方案由白名单环境与 launcher 重写求解，全量替换继承环境。</summary>
    private void ApplyIsolatedLaunch(ProcessStartInfo psi)
    {
        string platform = ResolvePlatformName();
        System.Collections.Generic.Dictionary<string, string> secrets = DecryptSecrets();
        string home = ResolveHomeDirectory();
        string loginPath = ResolveLoginPath();
        System.Func<string, string?> finder = BuildFileFinder(loginPath, platform);
        StdioLaunchPlan plan = McpStdioLaunch.Resolve(
            _config,
            secrets,
            platform,
            home,
            loginPath,
            finder
        );

        psi.FileName = plan.FileName;
        foreach (string arg in plan.Arguments)
        {
            psi.ArgumentList.Add(arg ?? string.Empty);
        }

        psi.Environment.Clear();
        foreach (var pair in plan.Environment)
        {
            psi.Environment[pair.Key] = pair.Value;
        }

        psi.CreateNoWindow = plan.WindowsHide;
    }

    /// <summary>凭据解密：明文只在内存中转交启动方案，解密失败记 warn 并跳过该项。</summary>
    private System.Collections.Generic.Dictionary<string, string> DecryptSecrets()
    {
        var plains = new System.Collections.Generic.Dictionary<string, string>(
            System.StringComparer.OrdinalIgnoreCase
        );
        foreach (McpCredential credential in _config.Env ?? System.Array.Empty<McpCredential>())
        {
            if (string.IsNullOrWhiteSpace(credential.Key))
            {
                continue;
            }

            string plain = SecretProtector.Unprotect(credential.Encrypted);
            if (string.IsNullOrEmpty(plain))
            {
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的环境凭据 '{credential.Key}' 无法解密（可能来自其它机器），已跳过。"
                );
                continue;
            }

            plains[credential.Key] = plain;
        }

        return plains;
    }

    private static string ResolvePlatformName()
    {
        if (System.OperatingSystem.IsWindows())
        {
            return System.Environment.Is64BitOperatingSystem ? "win64" : "win32";
        }

        if (System.OperatingSystem.IsLinux())
        {
            return "linux";
        }

        return "darwin";
    }

    private static string ResolveHomeDirectory()
    {
        string home = System.Environment.GetFolderPath(
            System.Environment.SpecialFolder.UserProfile
        );
        if (!string.IsNullOrEmpty(home))
        {
            return home;
        }

        return System.Environment.GetEnvironmentVariable("HOME")
            ?? System.Environment.GetEnvironmentVariable("USERPROFILE")
            ?? string.Empty;
    }

    /// <summary>
    /// 登录 PATH 组装：读用户级环境变量，缺失时回退进程 PATH 并记 warn。
    /// 用户 PATH 拼上进程 PATH，保证系统目录不丢失；旧系统同样走注册表用户项。
    /// </summary>
    private string ResolveLoginPath()
    {
        string? userPath = null;
        if (System.OperatingSystem.IsWindows())
        {
            try
            {
                userPath = System.Environment.GetEnvironmentVariable(
                    "PATH",
                    System.EnvironmentVariableTarget.User
                );
            }
            catch
            {
                userPath = null;
            }
        }

        string processPath = System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(userPath))
        {
            HaloLogger.App.Warn($"MCP server '{_serverId}' 未读到登录 PATH，已回退进程 PATH。");
            return processPath;
        }

        if (string.IsNullOrEmpty(processPath))
        {
            return userPath;
        }

        char separator = System.OperatingSystem.IsWindows() ? ';' : ':';
        return userPath + separator + processPath;
    }

    /// <summary>
    /// 文件探测闭包：裸名沿登录 PATH 目录搜索，绝对路径直接判存在；IO 隔离在此，方案求解保持纯粹。
    /// </summary>
    private static System.Func<string, string?> BuildFileFinder(string loginPath, string platform)
    {
        bool isWindows = (platform ?? string.Empty)
            .Trim()
            .StartsWith("win", System.StringComparison.OrdinalIgnoreCase);
        char separator = isWindows ? ';' : ':';
        string[] dirs = (loginPath ?? string.Empty).Split(
            separator,
            System.StringSplitOptions.RemoveEmptyEntries
        );
        string[] extensions = isWindows
            ? new[] { string.Empty, ".exe", ".cmd", ".bat" }
            : new[] { string.Empty };

        return query =>
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return null;
            }

            string name = query.Trim();
            try
            {
                if (name.IndexOfAny(new[] { '/', '\\' }) >= 0 || System.IO.Path.IsPathRooted(name))
                {
                    return System.IO.File.Exists(name) ? System.IO.Path.GetFullPath(name) : null;
                }

                bool skipWindowsApps =
                    isWindows
                    && (
                        name.Equals("python", System.StringComparison.OrdinalIgnoreCase)
                        || name.Equals("python3", System.StringComparison.OrdinalIgnoreCase)
                        || name.Equals("py", System.StringComparison.OrdinalIgnoreCase)
                    );
                foreach (string rawDir in dirs)
                {
                    string dir = rawDir.Trim().Trim('"');
                    if (string.IsNullOrEmpty(dir))
                    {
                        continue;
                    }

                    if (
                        skipWindowsApps
                        && dir.IndexOf("WindowsApps", System.StringComparison.OrdinalIgnoreCase)
                            >= 0
                    )
                    {
                        continue;
                    }

                    foreach (string extension in extensions)
                    {
                        string candidate = System.IO.Path.Combine(dir, name + extension);
                        if (System.IO.File.Exists(candidate))
                        {
                            return System.IO.Path.GetFullPath(candidate);
                        }
                    }
                }

                return null;
            }
            catch
            {
                return null;
            }
        };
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
        using var registration = ct.Register(() =>
        {
            _pending.TryFail(
                id,
                new McpTransportException($"MCP server '{_serverId}' 的请求 '{method}' 已被取消。")
            );
            SendCancellationNotice(method, id);
        });

        WriteFrame(BuildFrame(method, parameters, id));

        using var timeoutCts = new CancellationTokenSource();
        Task timeoutTask = Task.Delay(
            Math.Max(1, ResolveTimeoutBudgetMs(method)),
            timeoutCts.Token
        );
        Task settled = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);
        try
        {
            timeoutCts.Cancel();
        }
        catch
        {
            // 延时任务清理失败不影响已 settled 的请求结果。
        }

        if (settled == timeoutTask)
        {
            _pending.TryFail(
                id,
                new McpTransportException($"MCP server '{_serverId}' 的请求 '{method}' 超时（TIMEOUT）。")
            );
            _pending.Break();
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// 调用方取消时尽力而为补发取消通知；握手请求取消则直接关闭通道，避免半握手连接残留。
    /// </summary>
    private void SendCancellationNotice(string method, int requestId)
    {
        if (string.Equals(method, McpProtocolClient.Methods.Initialize, StringComparison.Ordinal))
        {
            try
            {
                _ = CloseAsync(CancellationToken.None);
            }
            catch
            {
                // 关闭通道失败不掩盖原始取消。
            }

            return;
        }

        try
        {
            using var notice = JsonDocument.Parse(
                $"{{\"requestId\":{requestId},\"reason\":\"cancelled\"}}"
            );
            _ = SendNotificationAsync(
                McpHttpTransportShared.CancelledNotificationMethod,
                notice.RootElement.Clone(),
                CancellationToken.None
            );
        }
        catch
        {
            // 取消通知尽力而为，发送失败不掩盖原始取消。
        }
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
        _opened = false;

        var process = _process;
        if (process != null)
        {
            try
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch
                    {
                        // 标准输入已不可写，直接进入强杀路径。
                    }

                    using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task exitedTask = process.WaitForExitAsync(graceCts.Token);
                    Task elapsedTask = Task.Delay(1000, graceCts.Token);
                    await Task.WhenAny(exitedTask, elapsedTask).ConfigureAwait(false);
                    try
                    {
                        graceCts.Cancel();
                    }
                    catch
                    {
                        // 优雅等待清理失败不影响后续强杀。
                    }

                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch
            {
                // 进程已退出或无权限，忽略。
            }
        }

        await DisposeProcessAsync(process, ct).ConfigureAwait(false);
        _process = null;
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
        _opened = false;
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

    /// <summary>桌面端无对外服务能力，对 server 反向请求统一回方法不支持，不挂起在途请求。</summary>
    private void ReplyMethodNotSupported(int id)
    {
        try
        {
            WriteFrame(McpHttpTransportShared.BuildMethodNotSupportedResponse(id));
        }
        catch
        {
            // 回复通道已断则忽略，读循环收尾统一唤醒等待方。
        }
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
                    if (McpJsonRpcFrameCodec.TryGetMethod(frame.Value, out _))
                    {
                        ReplyMethodNotSupported(id);
                    }
                    else if (
                        McpJsonRpcFrameCodec.TryGetError(frame.Value, out int code, out string msg)
                    )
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
                        else
                        {
                            _pending.TryFail(
                                id,
                                new McpProtocolException(
                                    McpHttpTransportShared.InvalidResponseCode,
                                    $"MCP server '{_serverId}' 的响应缺少可用片段，已判非法响应（INVALID_RESPONSE）。"
                                )
                            );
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
            ReportProcessExit();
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

                AppendStderrTail(line);
                HaloLogger.App.Debug($"[MCP:{_serverId}] {HaloLogger.MaskSensitiveText(line)}");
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

    /// <summary>只保留最后 500 字符的诊断尾巴，凭证明文不进日志。</summary>
    private void AppendStderrTail(string line)
    {
        lock (_stderrLock)
        {
            _stderrTail.Append(line);
            _stderrTail.Append('\n');
            if (_stderrTail.Length > MaxStderrTailChars)
            {
                _stderrTail.Remove(0, _stderrTail.Length - MaxStderrTailChars);
            }
        }
    }

    /// <summary>子进程意外退出时附带诊断尾巴上报；正常关闭不打扰。</summary>
    private void ReportProcessExit()
    {
        try
        {
            if (!_opened)
            {
                return;
            }

            var process = _process;
            if (process == null || !process.HasExited)
            {
                return;
            }

            int code;
            try
            {
                code = process.ExitCode;
            }
            catch
            {
                code = -1;
            }

            string tail;
            lock (_stderrLock)
            {
                tail = _stderrTail.ToString();
            }

            HaloLogger.App.Warn(
                $"MCP server '{_serverId}' 的进程已退出（码 {code}），stderr 尾部：{HaloLogger.MaskSensitiveText(tail)}"
            );
        }
        catch
        {
            // 退出上报失败不影响通道收尾。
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
