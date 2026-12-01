using System.Collections.Concurrent;
using Host.Desktop.Infrastructure.Logging;

namespace Host.Desktop.Tools.BuiltIn;

/// <summary>
/// 一次性覆写确认票据的消费结果（只增不改，供执行层映射错误码）。
/// </summary>
public enum PendingConsumeOutcome
{
    /// <summary>消费成功（已从池中移除，调用方拥有该票据）。</summary>
    Consumed,

    /// <summary>票据不存在、已被消费或 id 非法（不碰字典）。</summary>
    NotFound,

    /// <summary>会话/工作区归属对不上（不删除他会话票据）。</summary>
    SessionMismatch,

    /// <summary>票据已过期（已从池中移除）。</summary>
    Expired,
}

/// <summary>
/// write_file 一次性覆写确认票据池：会话级短 TTL，多票据并存。
/// 拒绝覆写时把正文快照存入票据，确认轮凭短 token 重放，无需重发全文。
/// 并发：只用 ConcurrentDictionary 原子操作 + Interlocked，不持长临界锁。
/// 日志只记 token 与路径，不记正文明文。
/// </summary>
public static class PendingOverwriteStore
{
    /// <summary>票据默认存活秒数（覆盖长任务多轮；单测可覆盖，如 1）。</summary>
    public static int DefaultTtlSec = 600;

    /// <summary>每会话最多并存票据数（超限淘汰本会话最旧；单测可覆盖）。</summary>
    public static int MaxPerSession = 20;

    /// <summary>票据 id 前缀（执行层格式守卫依赖此前缀做快速拒绝）。</summary>
    public const string TokenPrefix = "wpend_";

    /// <summary>单张票据：正文快照 + 归属 + 过期 + 重放参数。</summary>
    public sealed class PendingOverwrite
    {
        public string ConfirmToken { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public string WorkspaceId { get; init; } = string.Empty;
        public string AbsolutePath { get; init; } = string.Empty;
        public string DisplayPath { get; init; } = string.Empty;
        public string Content { get; init; } = string.Empty;
        public string ContentHashAtReject { get; init; } = string.Empty;
        public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime ExpiresAtUtc { get; init; } = DateTime.UtcNow;
        public string? EolArg { get; init; }
        public int? MaxBytesReq { get; init; }
        public string? ExpectedHash { get; init; }

        /// <summary>0/1：CompareExchange 防双消费（TryRemove 已是原子门，此为可观测位）。</summary>
        public int Consumed;
    }

    private static readonly ConcurrentDictionary<string, PendingOverwrite> _byId =
        new(StringComparer.Ordinal);

    /// <summary>当前池内票据总数（诊断/单测用）。</summary>
    public static int Count => _byId.Count;

    /// <summary>
    /// 建票：拒绝覆写时存入正文快照。超限先淘汰本会话最旧一张（淘汰即焚）。
    /// 每次建票顺带清一次过期票据。
    /// </summary>
    public static PendingOverwrite TryCreate(
        string sessionId,
        string workspaceId,
        string workspaceRoot,
        string filePathArg,
        string content,
        string contentHashAtReject,
        string? eolArg = null,
        int? maxBytesReq = null,
        string? expectedHash = null
    )
    {
        string sid = (sessionId ?? string.Empty).Trim();
        string ws = (workspaceId ?? string.Empty).Trim();
        string absPath = NormalizeAbsolutePath(workspaceRoot, filePathArg);
        string display = ToDisplayPath(workspaceRoot, absPath, filePathArg);
        DateTime now = DateTime.UtcNow;
        var entry = new PendingOverwrite
        {
            ConfirmToken = TokenPrefix + Guid.NewGuid().ToString("N")[..16],
            SessionId = sid,
            WorkspaceId = ws,
            AbsolutePath = absPath,
            DisplayPath = display,
            Content = content ?? string.Empty,
            ContentHashAtReject = contentHashAtReject ?? string.Empty,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddSeconds(Math.Clamp(DefaultTtlSec, 1, 3600)),
            EolArg = eolArg,
            MaxBytesReq = maxBytesReq,
            ExpectedHash = expectedHash,
        };

        SweepExpired(now);
        EvictOldestIfFull(sid);
        _byId[entry.ConfirmToken] = entry;
        try
        {
            HaloLogger.App.Info(
                $"覆写确认票据已签发：token={entry.ConfirmToken} file={display} bytes={entry.Content.Length}"
            );
        }
        catch { }
        return entry;
    }

    /// <summary>
    /// 消费票据（确认轮）：成功即 TryRemove；归属错不删他会话票据；过期删并报过期。
    /// 每次消费顺带清一次过期票据。
    /// </summary>
    public static (PendingConsumeOutcome Outcome, PendingOverwrite? Entry) TryConsume(
        string? confirmToken,
        string sessionId,
        string workspaceId
    )
    {
        string token = (confirmToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(token))
        {
            return (PendingConsumeOutcome.NotFound, null);
        }

        // 目标票据先验归属与过期（过期删并报过期码），再顺带清其他过期项；
        // 顺序不可反，否则 Sweep 会抢先删掉目标票据导致过期码丢失。
        if (!_byId.TryGetValue(token, out var entry))
        {
            SweepExpired(DateTime.UtcNow);
            return (PendingConsumeOutcome.NotFound, null);
        }

        string sid = (sessionId ?? string.Empty).Trim();
        string ws = (workspaceId ?? string.Empty).Trim();
        if (
            !string.Equals(entry.SessionId, sid, StringComparison.Ordinal)
            || !string.Equals(entry.WorkspaceId, ws, StringComparison.Ordinal)
        )
        {
            return (PendingConsumeOutcome.SessionMismatch, null);
        }

        if (DateTime.UtcNow > entry.ExpiresAtUtc)
        {
            _byId.TryRemove(token, out _);
            SweepExpired(DateTime.UtcNow);
            return (PendingConsumeOutcome.Expired, null);
        }

        if (!_byId.TryRemove(token, out var removed))
        {
            SweepExpired(DateTime.UtcNow);
            return (PendingConsumeOutcome.NotFound, null);
        }

        SweepExpired(DateTime.UtcNow);

        Interlocked.CompareExchange(ref removed.Consumed, 1, 0);
        try
        {
            HaloLogger.App.Info(
                $"覆写确认票据已消费：token={token} file={removed.DisplayPath} bytes={removed.Content.Length}"
            );
        }
        catch { }
        return (PendingConsumeOutcome.Consumed, removed);
    }

    /// <summary>
    /// 只读验票（预览用，不烧票）：归属与过期照验，不从池中移除。
    /// </summary>
    public static (PendingConsumeOutcome Outcome, PendingOverwrite? Entry) TryPeek(
        string? confirmToken,
        string sessionId,
        string workspaceId
    )
    {
        string token = (confirmToken ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(token))
        {
            return (PendingConsumeOutcome.NotFound, null);
        }

        if (!_byId.TryGetValue(token, out var entry))
        {
            return (PendingConsumeOutcome.NotFound, null);
        }

        string sid = (sessionId ?? string.Empty).Trim();
        string ws = (workspaceId ?? string.Empty).Trim();
        if (
            !string.Equals(entry.SessionId, sid, StringComparison.Ordinal)
            || !string.Equals(entry.WorkspaceId, ws, StringComparison.Ordinal)
        )
        {
            return (PendingConsumeOutcome.SessionMismatch, null);
        }

        if (DateTime.UtcNow > entry.ExpiresAtUtc)
        {
            _byId.TryRemove(token, out _);
            return (PendingConsumeOutcome.Expired, null);
        }

        return (PendingConsumeOutcome.Consumed, entry);
    }

    /// <summary>文件被他路成功写入后调用：清掉同路径残票，防旧票据复活。</summary>
    public static void InvalidateByFile(string absolutePath)
    {
        string target = NormalizeAbsolutePath(null, absolutePath);
        foreach (var kv in _byId)
        {
            if (string.Equals(kv.Value.AbsolutePath, target, StringComparison.OrdinalIgnoreCase))
            {
                _byId.TryRemove(kv.Key, out _);
            }
        }
    }

    /// <summary>清掉所有过期票据，返回清理张数（单测可直接调）。</summary>
    public static int SweepExpired() => SweepExpired(DateTime.UtcNow);

    private static int SweepExpired(DateTime now)
    {
        int removed = 0;
        foreach (var kv in _byId)
        {
            if (now > kv.Value.ExpiresAtUtc && _byId.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }
        return removed;
    }

    /// <summary>单测隔离：清空全池（静态 TTL/容量字段由各用例自行恢复，不在此动）。</summary>
    public static void ClearForTests() => _byId.Clear();

    private static void EvictOldestIfFull(string sessionId)
    {
        int cap = Math.Max(1, MaxPerSession);
        PendingOverwrite? oldest = null;
        int sessionCount = 0;
        foreach (var kv in _byId)
        {
            if (!string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }
            sessionCount++;
            if (oldest == null || kv.Value.CreatedAtUtc < oldest.CreatedAtUtc)
            {
                oldest = kv.Value;
            }
        }

        if (sessionCount >= cap && oldest != null)
        {
            _byId.TryRemove(oldest.ConfirmToken, out _);
        }
    }

    private static string NormalizeAbsolutePath(string? workspaceRoot, string? filePathArg)
    {
        try
        {
            string arg = (filePathArg ?? string.Empty).Trim();
            if (Path.IsPathRooted(arg))
            {
                return Path.GetFullPath(arg);
            }
            string root = string.IsNullOrWhiteSpace(workspaceRoot)
                ? Directory.GetCurrentDirectory()
                : workspaceRoot;
            return Path.GetFullPath(Path.Combine(root, arg));
        }
        catch
        {
            return (filePathArg ?? string.Empty).Trim();
        }
    }

    private static string ToDisplayPath(
        string? workspaceRoot,
        string absolutePath,
        string? filePathArg
    )
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                string rel = Path.GetRelativePath(Path.GetFullPath(workspaceRoot), absolutePath);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                {
                    return rel.Replace('\\', '/');
                }
            }
        }
        catch { }
        return (filePathArg ?? absolutePath).Trim().Replace('\\', '/');
    }
}
