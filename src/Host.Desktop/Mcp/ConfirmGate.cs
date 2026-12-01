using System.Collections.Concurrent;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Mcp;

/// <summary>确认门结果。</summary>
public enum ConfirmOutcome
{
    /// <summary>用户确认放行。</summary>
    Confirmed,

    /// <summary>用户拒绝执行。</summary>
    Denied,

    /// <summary>等待超时未答复。</summary>
    Timeout,

    /// <summary>调用被取消。</summary>
    Cancelled,

    /// <summary>无法挂起（缺少会话上下文 / 已有其它待回答提问）。</summary>
    Unavailable,
}

/// <summary>
/// MCP 调用前确认门：在真正 CallToolAsync 之前阻塞，复用 ask_user 的弹窗与票据机制
/// （agent:ask-user-requested / resolveAskUser），与 server-ctrl「危险检查与写命令同批、不可后置」
/// 的安全原则一致。每个会话同时只允许一个待确认项；第二并发直接判 Unavailable。
/// </summary>
public static class ConfirmGate
{
    /// <summary>默认等待 300s；单测可覆盖（如 1s）。</summary>
    public static int DefaultTimeoutSec = 300;

    internal sealed class Pending
    {
        public string TicketId { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public TaskCompletionSource<ConfirmOutcome> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly ConcurrentDictionary<string, Pending> _pendings =
        new(StringComparer.Ordinal);

    public static bool HasPending(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _pendings.ContainsKey(sessionId.Trim());

    public static void ClearAll() => _pendings.Clear();

    /// <summary>查询当前待确认 ticket（诊断/单测用；无 pending 返回 null）。</summary>
    public static string? TryGetTicket(string sessionId) =>
        _pendings.TryGetValue((sessionId ?? string.Empty).Trim(), out var p) ? p.TicketId : null;

    /// <summary>
    /// 发起一次确认：登记 pending 并推送确认弹窗。调用方随后 <see cref="WaitForAsync"/> 阻塞。
    /// 已有未完成 pending 时返回 Created=false（不重复弹窗）。
    /// </summary>
    public static (bool Created, string TicketId, string? ConflictTicket) TryCreate(
        string sessionId,
        string title,
        string detail
    )
    {
        string sid = (sessionId ?? string.Empty).Trim();
        string ticket = "confirm_" + Guid.NewGuid().ToString("N")[..16];
        var pending = new Pending { TicketId = ticket, SessionId = sid };

        while (true)
        {
            if (_pendings.TryAdd(sid, pending))
            {
                PublishRequested(sid, ticket, title, detail);
                return (true, ticket, null);
            }

            if (_pendings.TryGetValue(sid, out var existing))
            {
                if (existing.Tcs.Task.IsCompleted)
                {
                    if (_pendings.TryRemove(new KeyValuePair<string, Pending>(sid, existing)))
                    {
                        continue;
                    }

                    return (false, string.Empty, existing.TicketId);
                }

                return (false, string.Empty, existing.TicketId);
            }
        }
    }

    /// <summary>
    /// 阻塞等待用户答复；超时/取消/无法挂起都转为对应 <see cref="ConfirmOutcome"/>，绝不挂起或抛异常。
    /// </summary>
    public static async Task<ConfirmOutcome> WaitForAsync(
        string sessionId,
        string ticketId,
        int timeoutSec,
        CancellationToken ct
    )
    {
        string sid = (sessionId ?? string.Empty).Trim();
        if (!_pendings.TryGetValue(sid, out var pending) || pending.TicketId != ticketId)
        {
            return ConfirmOutcome.Unavailable;
        }

        int waitSec = Math.Clamp(timeoutSec, 1, 3600);
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waitTask = pending.Tcs.Task;
            var completed = await Task.WhenAny(
                    waitTask,
                    Task.Delay(TimeSpan.FromSeconds(waitSec), linkedCts.Token)
                )
                .ConfigureAwait(false);
            if (completed != waitTask)
            {
                linkedCts.Token.ThrowIfCancellationRequested();
                RemovePending(sid, pending);
                return ConfirmOutcome.Timeout;
            }

            return await waitTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RemovePending(sid, pending);
            return ConfirmOutcome.Cancelled;
        }
    }

    /// <summary>前端提交确认结果（ticket 必须匹配，否则返回 false）。approved=true 放行。</summary>
    public static bool TryResolve(string sessionId, string ticketId, bool approved)
    {
        string sid = (sessionId ?? string.Empty).Trim();
        if (!_pendings.TryGetValue(sid, out var pending))
        {
            return false;
        }

        if (
            !string.Equals(
                pending.TicketId,
                (ticketId ?? string.Empty).Trim(),
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        RemovePending(sid, pending);
        pending.Tcs.TrySetResult(approved ? ConfirmOutcome.Confirmed : ConfirmOutcome.Denied);
        PublishResolved(sid, pending.TicketId, approved ? "confirmed" : "denied");
        return true;
    }

    private static void RemovePending(string sessionId, Pending pending)
    {
        _pendings.TryRemove(new KeyValuePair<string, Pending>(sessionId, pending));
    }

    private static void PublishRequested(
        string sessionId,
        string ticketId,
        string title,
        string detail
    )
    {
        try
        {
            HaloAgent.Bridge.Contracts.BridgeEvents.Publish(
                "agent:mcp-confirm-requested",
                new
                {
                    sessionId,
                    ticketId,
                    title,
                    detail
                }
            );
        }
        catch
        { /* 事件失败不影响确认流程 */
        }
    }

    private static void PublishResolved(string sessionId, string ticketId, string outcome)
    {
        try
        {
            HaloAgent.Bridge.Contracts.BridgeEvents.Publish(
                "agent:mcp-confirm-resolved",
                new
                {
                    sessionId,
                    ticketId,
                    outcome
                }
            );
            HaloLogger.App.Info($"MCP 调用确认结束：session={sessionId} outcome={outcome}");
        }
        catch
        { /* ignore */
        }
    }
}
