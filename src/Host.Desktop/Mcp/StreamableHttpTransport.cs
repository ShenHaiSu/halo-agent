using System.Net.Http.Headers;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>
/// Streamable HTTP 传输：单次 POST &lt;url&gt;，按 MCP 规范带
/// Accept: application/json, text/event-stream。响应按 Content-Type 分支：
/// JSON 直接解析；SSE 复用事件解析按 id 匹配。无长连接，Notifications 通常为空。
/// 复用 HaloHttpClientFactory（代理 + TLS1.2），Header 凭据解密注入，明文不落日志。
/// </summary>
public sealed class StreamableHttpTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly PendingRequestSet _pending;
    private readonly McpNotificationHub _notifications = new();
    private readonly string _serverId;
    private readonly Func<HttpClient> _clientFactory;

    private HttpClient? _client;
    private int _nextRequestId;
    private bool _opened;
    private bool _disposed;
    private string? _sessionId;
    private readonly object _sessionLock = new();

    public StreamableHttpTransport(
        McpServerConfig config,
        string? serverId = null,
        Func<HttpClient>? clientFactory = null
    )
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _serverId = string.IsNullOrWhiteSpace(serverId) ? config.Id : serverId!;
        _pending = new PendingRequestSet(_serverId);
        _clientFactory = clientFactory ?? (() => new HttpClient());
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

        var frame = McpHttpTransportShared.BuildRequest(method, parameters, id);
        await PostAsync(frame, id, ct).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task SendNotificationAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct
    )
    {
        EnsureOpen();
        var frame = McpHttpTransportShared.BuildNotification(method, parameters);
        await PostAsync(frame, null, ct).ConfigureAwait(false);
    }

    public Task CloseAsync(CancellationToken ct)
    {
        _pending.Break();
        lock (_sessionLock)
        {
            _sessionId = null;
        }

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
        lock (_sessionLock)
        {
            _sessionId = null;
        }

        _client?.Dispose();
        _client = null;
        _notifications.Complete();
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    private async Task PostAsync(
        Dictionary<string, object?> frame,
        int? expectId,
        CancellationToken ct
    )
    {
        var client =
            _client ?? throw new McpTransportException($"MCP server '{_serverId}' 的通道未打开。");
        using var request = BuildRequestMessage(frame);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_config.TimeoutSeconds));
        HttpResponseMessage response;
        try
        {
            response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pending.Break();
            throw new McpTransportException($"MCP server '{_serverId}' 的请求失败：{ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _pending.Break();
                throw new McpTransportException(
                    $"MCP server '{_serverId}' 返回 HTTP {(int)response.StatusCode}。"
                );
            }

            CaptureSessionId(response);

            string contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await response
                    .Content.ReadAsStreamAsync()
                    .ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                await McpHttpTransportShared
                    .ReadSseAsync(reader, ct, (_, data) => DispatchSseData(data))
                    .ConfigureAwait(false);
            }
            else
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                DispatchSseData(body);
            }
        }

        if (expectId.HasValue && _pending.Count > 0)
        {
            // 响应里没有匹配 id（异常 server）：唤醒等待方避免悬挂。
            _pending.TryFail(
                expectId.Value,
                new McpTransportException($"MCP server '{_serverId}' 的响应缺少 id {expectId.Value}。")
            );
        }
    }

    private HttpRequestMessage BuildRequestMessage(Dictionary<string, object?> frame)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _config.Url)
        {
            Content = new StringContent(
                McpHttpTransportShared.Encode(frame),
                System.Text.Encoding.UTF8,
                "application/json"
            ),
        };
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        McpHttpTransportShared.ApplyHeaders(request, _config, _serverId);
        string? sessionId;
        lock (_sessionLock)
        {
            sessionId = _sessionId;
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    /// <summary>从 initialize 响应头捕获会话 id，后续请求自动携带（Streamable HTTP 有状态会话）。</summary>
    private void CaptureSessionId(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
        {
            if (string.Equals(header.Key, "Mcp-Session-Id", StringComparison.OrdinalIgnoreCase))
            {
                string? value = header.Value.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    lock (_sessionLock)
                    {
                        _sessionId = value;
                    }
                }

                return;
            }
        }
    }

    /// <summary>解析一段响应体（JSON 单帧或 SSE 多帧），按 id 关联或推入通知。</summary>
    private void DispatchSseData(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        // SSE 多帧：data 段以换行分隔多个 JSON 时逐行尝试。
        foreach (string line in raw.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var frame = McpJsonRpcFrameCodec.Decode(trimmed);
            if (frame == null)
            {
                continue;
            }

            if (McpJsonRpcFrameCodec.TryGetId(frame.Value, out int id))
            {
                if (McpJsonRpcFrameCodec.TryGetError(frame.Value, out int code, out string msg))
                {
                    _pending.TryFail(id, new McpProtocolException(code, msg));
                }
                else if (McpJsonRpcFrameCodec.TryGetResult(frame.Value) is { } result)
                {
                    _pending.TryComplete(id, result);
                }
            }
            else
            {
                _notifications.Publish(frame.Value);
            }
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
