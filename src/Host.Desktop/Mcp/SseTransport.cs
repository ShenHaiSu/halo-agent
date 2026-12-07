using System.Net.Http.Headers;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>
/// SSE 传输：GET &lt;url&gt;（Accept: text/event-stream）建立长连接，逐 data: 事件解析 JSON-RPC
/// 响应并按 id 匹配；请求走 POST（endpoint 由 server 在 initialize 的 endpoint 事件告知，
/// 缺省回退配置 url）。复用 HaloHttpClientFactory（代理 + TLS1.2），Header 凭据解密注入。
/// 网络异常/超时 → McpTransportException；Dispose 取消长连接并释放流。
/// </summary>
public sealed class SseTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly PendingRequestSet _pending;
    private readonly McpNotificationHub _notifications = new();
    private readonly string _serverId;
    private readonly Func<HttpClient> _clientFactory;

    private readonly object _endpointLock = new();
    private HttpClient? _client;
    private CancellationTokenSource? _streamCts;
    private string? _postEndpoint;
    private int _nextRequestId;
    private bool _opened;
    private bool _disposed;

    /// <summary>单次调用预算覆盖（毫秒）：缺省跟随配置解析；单测可收紧以快速验证超时路径。</summary>
    internal int? CallTimeoutBudgetMsOverride { get; set; }

    /// <summary>按请求方法解析本次超时预算：握手走连接预算，其余走调用预算。</summary>
    internal int ResolveTimeoutBudgetMs(string? method) =>
        McpHttpTransportShared.ResolveTimeoutBudgetMs(_config, method, CallTimeoutBudgetMsOverride);

    public SseTransport(
        McpServerConfig config,
        string? serverId = null,
        Func<HttpClient>? clientFactory = null
    )
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serverId = string.IsNullOrWhiteSpace(serverId) ? config.Id : serverId!;
        _pending = new PendingRequestSet(_serverId);
        _clientFactory = clientFactory ?? McpHttpTransportShared.CreateSharedClient;
    }

    public IObservable<JsonElement> Notifications => _notifications;

    public Task OpenAsync(CancellationToken ct)
    {
        if (_opened)
        {
            return Task.CompletedTask;
        }

        _client = _clientFactory();
        _opened = true;
        _streamCts = new CancellationTokenSource();
        var client = _client;
        _ = Task.Run(() => ReadStreamLoopAsync(client, _streamCts.Token));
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
        using var registration = ct.Register(() =>
        {
            _pending.TryFail(
                id,
                new McpTransportException($"MCP server '{_serverId}' 的请求 '{method}' 已被取消。")
            );
            SendCancellationNotice(method, id);
        });

        var frame = McpHttpTransportShared.BuildRequest(method, parameters, id);
        await PostAsync(frame, ct).ConfigureAwait(false);

        // 无体回应经长连接回推，此处按调用预算等待，避免不回推时永久悬挂。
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

        JsonElement snapshot;
        try
        {
            using var notice = JsonDocument.Parse(
                $"{{\"requestId\":{requestId},\"reason\":\"cancelled\"}}"
            );
            snapshot = notice.RootElement.Clone();
        }
        catch
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendNotificationAsync(
                        McpHttpTransportShared.CancelledNotificationMethod,
                        snapshot,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                // 取消通知尽力而为，发送失败不掩盖原始取消。
            }
        });
    }

    public async Task SendNotificationAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct
    )
    {
        EnsureOpen();
        var frame = McpHttpTransportShared.BuildNotification(method, parameters);
        await PostAsync(frame, ct).ConfigureAwait(false);
    }

    public Task CloseAsync(CancellationToken ct)
    {
        _pending.Break();
        CancelStream();
        _client?.Dispose();
        _client = null;
        _opened = false;
        _notifications.Complete();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pending.CancelAll();
        CancelStream();
        _client?.Dispose();
        _client = null;
        _notifications.Complete();
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    private async Task ReadStreamLoopAsync(HttpClient client, CancellationToken ct)
    {
        string url = ResolveEndpoint();
        HttpRequestMessage request;
        try
        {
            request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            McpHttpTransportShared.ApplyHeaders(request, _config, _serverId);
        }
        catch (Exception ex)
        {
            _pending.Break();
            HaloLogger.App.Warn(
                $"MCP server '{_serverId}' 的 SSE 连接构建失败：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
            return;
        }

        HttpResponseMessage? response = null;
        try
        {
            response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _pending.Break();
                HaloLogger.App.Warn(
                    $"MCP server '{_serverId}' 的 SSE 连接返回 HTTP {(int)response.StatusCode}。"
                );
                response.Dispose();
                return;
            }

            await using var stream = await response
                .Content.ReadAsStreamAsync()
                .ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            await McpHttpTransportShared.ReadSseAsync(reader, ct, OnSseEvent).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn(
                $"MCP server '{_serverId}' 的 SSE 连接中断：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
        finally
        {
            response?.Dispose();
            _pending.Break();
            _notifications.Complete();
        }
    }

    private void OnSseEvent(string? eventName, string data)
    {
        if (string.Equals(eventName, "endpoint", StringComparison.OrdinalIgnoreCase))
        {
            lock (_endpointLock)
            {
                _postEndpoint = data.Trim();
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(data))
        {
            return;
        }

        var frame = McpJsonRpcFrameCodec.Decode(data);
        if (frame == null)
        {
            return;
        }

        if (McpJsonRpcFrameCodec.TryGetId(frame.Value, out int id))
        {
            if (McpJsonRpcFrameCodec.TryGetMethod(frame.Value, out _))
            {
                ReplyMethodNotSupported(id);
            }
            else if (McpJsonRpcFrameCodec.TryGetError(frame.Value, out int code, out string msg))
            {
                _pending.TryFail(id, new McpProtocolException(code, msg));
            }
            else if (McpJsonRpcFrameCodec.TryGetResult(frame.Value) is { } result)
            {
                _pending.TryComplete(id, result);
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
        else
        {
            _notifications.Publish(frame.Value);
        }
    }

    /// <summary>桌面端无对外服务能力，对 server 反向请求统一回方法不支持，不挂起在途请求。</summary>
    private void ReplyMethodNotSupported(int id)
    {
        try
        {
            var frame = McpHttpTransportShared.BuildMethodNotSupportedResponse(id);
            _ = Task.Run(async () =>
            {
                try
                {
                    await PostAsync(frame, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 反向请求的拒绝回复尽力而为。
                }
            });
        }
        catch
        {
            // 反向请求的拒绝回复尽力而为。
        }
    }

    private async Task PostAsync(Dictionary<string, object?> frame, CancellationToken ct)
    {
        var client =
            _client ?? throw new McpTransportException($"MCP server '{_serverId}' 的通道未打开。");
        string endpoint = ResolveEndpoint();
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(
                McpHttpTransportShared.Encode(frame),
                System.Text.Encoding.UTF8,
                "application/json"
            ),
        };
        McpHttpTransportShared.ApplyHeaders(request, _config, _serverId);

        int postBudgetMs = ResolveTimeoutBudgetMs(McpHttpTransportShared.TryReadMethod(frame));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(postBudgetMs);
        try
        {
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _pending.Break();
                throw new McpTransportException(
                    $"MCP server '{_serverId}' 返回 HTTP {(int)response.StatusCode}。"
                );
            }

            // 202/204 无体：响应经 SSE 长连接回推，等待方由 OnSseEvent 唤醒。
            if (response.Content.Headers.ContentLength == 0)
            {
                return;
            }

            string contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await response
                    .Content.ReadAsStreamAsync()
                    .ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                await McpHttpTransportShared
                    .ReadSseAsync(reader, ct, OnSseEvent)
                    .ConfigureAwait(false);
            }
            else
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                OnSseEvent(null, body);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _pending.Break();
            if (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new McpTransportException($"MCP server '{_serverId}' 的请求超时（TIMEOUT）。", ex);
            }

            throw new McpTransportException($"MCP server '{_serverId}' 的请求失败：{ex.Message}", ex);
        }
    }

    private string ResolveEndpoint()
    {
        lock (_endpointLock)
        {
            if (!string.IsNullOrWhiteSpace(_postEndpoint))
            {
                return _postEndpoint!;
            }
        }

        if (
            string.IsNullOrWhiteSpace(_config.Url)
            || !(
                _config.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || _config.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的 url 为空或非法。");
        }

        return _config.Url;
    }

    private void CancelStream()
    {
        try
        {
            _streamCts?.Cancel();
        }
        catch
        {
            // 忽略取消异常。
        }
    }

    private void EnsureOpen()
    {
        if (!_opened || _client == null)
        {
            throw new McpTransportException($"MCP server '{_serverId}' 的连接尚未打开。");
        }
    }
}
