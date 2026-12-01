using System.Text.Json;

namespace Host.Desktop.Mcp;

/// <summary>
/// 字节通道抽象：只负责发送/接收/通知/断开，不懂 MCP 语义、不组装 JSON-RPC 报文。
/// 三种实现（stdio / SSE / Streamable HTTP）可互换、可注入测试替身。
/// </summary>
public interface IMcpTransport : IAsyncDisposable
{
    Task OpenAsync(CancellationToken ct);

    Task<JsonElement> SendRequestAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct
    );

    Task SendNotificationAsync(string method, JsonElement? parameters, CancellationToken ct);

    /// <summary>服务端推送（progress 等）；无 id 的帧推入此流。</summary>
    IObservable<JsonElement> Notifications { get; }

    Task CloseAsync(CancellationToken ct);
}

/// <summary>极小发布器：维护订阅者列表，支持推送与结束（不引第三方库）。</summary>
internal sealed class McpNotificationHub : IObservable<JsonElement>
{
    private readonly List<IObserver<JsonElement>> _observers = new();
    private readonly object _gate = new();
    private bool _done;

    public void Publish(JsonElement item)
    {
        List<IObserver<JsonElement>> snapshot;
        lock (_gate)
        {
            if (_done)
            {
                return;
            }

            snapshot = new List<IObserver<JsonElement>>(_observers);
        }

        foreach (var observer in snapshot)
        {
            try
            {
                observer.OnNext(item);
            }
            catch
            {
                // 分发异常吞掉，不影响请求链。
            }
        }
    }

    public void Complete()
    {
        List<IObserver<JsonElement>> snapshot;
        lock (_gate)
        {
            if (_done)
            {
                return;
            }

            _done = true;
            snapshot = new List<IObserver<JsonElement>>(_observers);
            _observers.Clear();
        }

        foreach (var observer in snapshot)
        {
            try
            {
                observer.OnCompleted();
            }
            catch
            {
                // 忽略订阅者异常。
            }
        }
    }

    public IDisposable Subscribe(IObserver<JsonElement> observer)
    {
        if (observer is null)
        {
            throw new ArgumentNullException(nameof(observer));
        }

        lock (_gate)
        {
            if (_done)
            {
                observer.OnCompleted();
                return new NoopRelease();
            }

            _observers.Add(observer);
        }

        return new Release(this, observer);
    }

    private sealed class Release : IDisposable
    {
        private readonly McpNotificationHub _owner;
        private IObserver<JsonElement>? _target;

        public Release(McpNotificationHub owner, IObserver<JsonElement> target)
        {
            _owner = owner;
            _target = target;
        }

        public void Dispose()
        {
            var t = System.Threading.Interlocked.Exchange(ref _target, null);
            if (t is null)
            {
                return;
            }

            lock (_owner._gate)
            {
                _owner._observers.Remove(t);
            }
        }
    }

    private sealed class NoopRelease : IDisposable
    {
        public void Dispose() { }
    }
}
