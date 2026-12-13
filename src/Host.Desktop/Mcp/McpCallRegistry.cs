namespace Host.Desktop.Mcp;

/// <summary>
/// 按会话分组登记调用取消源；整组取消只打断本组等待中的调用，不关闭共享连接。
/// 会话编排器的停止路径调用 <see cref="CancelSessionCalls"/> 即可打断该会话的远端调用，
/// 其它会话同享同一连接的调用不受影响（接线点见 08 验收，跨篇文件不动）。
/// </summary>
public sealed class McpCallRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _groups =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>
    /// 为一次调用登记取消源，返回与会话组联动的新令牌；调用结束必须经
    /// <see cref="Release"/> 摘除并释放，无会话归属时退化为普通透传。
    /// </summary>
    public CancellationToken Link(
        string? sessionId,
        CancellationToken callCt,
        out CancellationTokenSource? owned
    ) => Link(sessionId, callCt, CancellationToken.None, out owned);

    /// <summary>
    /// 双令牌版本：同时联动方法级取消与工具上下文取消，任一取消即打断本次调用。
    /// </summary>
    public CancellationToken Link(
        string? sessionId,
        CancellationToken first,
        CancellationToken second,
        out CancellationTokenSource? owned
    )
    {
        owned = null;
        bool firstArmed = first.CanBeCanceled;
        bool secondArmed = second.CanBeCanceled;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            if (!firstArmed && !secondArmed)
            {
                return CancellationToken.None;
            }

            if (firstArmed && secondArmed)
            {
                owned = CancellationTokenSource.CreateLinkedTokenSource(first, second);
                return owned.Token;
            }

            return firstArmed ? first : second;
        }

        // 有会话归属必建独立取消源：即使传入令牌均不可取消，会话停止仍能打断本次调用。
        owned =
            firstArmed && secondArmed
                ? CancellationTokenSource.CreateLinkedTokenSource(first, second)
                : firstArmed
                    ? CancellationTokenSource.CreateLinkedTokenSource(first)
                    : secondArmed
                        ? CancellationTokenSource.CreateLinkedTokenSource(second)
                        : new CancellationTokenSource();
        lock (_gate)
        {
            if (_disposed)
            {
                return owned.Token;
            }

            if (!_groups.TryGetValue(sessionId!, out var set))
            {
                set = new HashSet<CancellationTokenSource>();
                _groups[sessionId!] = set;
            }

            set.Add(owned);
        }

        return owned.Token;
    }

    /// <summary>调用结束摘除登记并释放；重复释放安全（幂等）。</summary>
    public void Release(string? sessionId, CancellationTokenSource? owned)
    {
        if (owned == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            lock (_gate)
            {
                if (_groups.TryGetValue(sessionId!, out var set))
                {
                    set.Remove(owned);
                    if (set.Count == 0)
                    {
                        _groups.Remove(sessionId!);
                    }
                }
            }
        }

        owned.Dispose();
    }

    /// <summary>
    /// 取消指定会话的全部在途调用；只取消令牌不处置连接，其它会话不受影响。
    /// 已释放的源会被跳过（摘除与取消竞态时容忍）。
    /// </summary>
    public void CancelSessionCalls(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        List<CancellationTokenSource> snapshot;
        lock (_gate)
        {
            if (!_groups.TryGetValue(sessionId, out var set) || set.Count == 0)
            {
                return;
            }

            snapshot = set.ToList();
        }

        foreach (var source in snapshot)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 调用已结束并释放：本组取消与摘除竞态，跳过即可。
            }
            catch
            {
                // 单个取消失败不影响同组其它调用。
            }
        }
    }

    /// <summary>退出时释放全部登记源；已摘除的不再重复释放。</summary>
    public void DisposeAll()
    {
        List<CancellationTokenSource> snapshot;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            snapshot = _groups.Values.SelectMany(set => set).ToList();
            _groups.Clear();
        }

        foreach (var source in snapshot)
        {
            try
            {
                source.Dispose();
            }
            catch
            {
                // 退出阶段尽力而为。
            }
        }
    }

    public void Dispose() => DisposeAll();
}
