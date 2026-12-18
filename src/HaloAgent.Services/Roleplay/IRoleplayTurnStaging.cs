namespace HaloAgent.Services.Roleplay;

/// <summary>世界书只读查询条件。query 为空/空白表示全量；limit 上限 100。</summary>
public sealed record WorldbookQuery
{
    public string? Query { get; init; }
    public bool IncludeDisabled { get; init; }
    public int Limit { get; init; } = 100;
    public string? Cursor { get; init; }
}

/// <summary>世界书条目投影：staged=true 表示来自本回合 staging overlay。</summary>
public sealed record WorldbookEntryProjection
{
    public string EntryId { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public int Order { get; init; }
    public int Version { get; init; }
    public string? Source { get; init; }
    public bool Staged { get; init; }
}

public sealed record WorldbookQueryProjection
{
    public IReadOnlyList<WorldbookEntryProjection> Entries { get; init; } =
        Array.Empty<WorldbookEntryProjection>();

    public string? NextCursor { get; init; }
    public int Total { get; init; }
}

/// <summary>单条世界书写入意图；CallId 用于回合内去重，TurnId 用于回执归属。</summary>
public sealed record WorldbookUpsert
{
    public string? EntryId { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public int ExpectedVersion { get; init; }
    public string CallId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
}

public sealed record WorldbookUpsertReceipt
{
    public string EntryId { get; init; } = string.Empty;
    public int Version { get; init; }
    public bool Staged { get; init; } = true;
    public string TurnId { get; init; } = string.Empty;
    public string CallId { get; init; } = string.Empty;
}

/// <summary>事件只读查询条件：since_seq 之后（不含）按 seq 升序，limit 上限 200。</summary>
public sealed record EventQuery
{
    public long SinceSeq { get; init; }
    public string? Tag { get; init; }
    public int Limit { get; init; } = 200;
}

public sealed record EventProjection
{
    public long Seq { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string? Source { get; init; }
    public string? OriginTurnId { get; init; }
    public bool Staged { get; init; }
}

public sealed record EventQueryProjection
{
    public IReadOnlyList<EventProjection> Events { get; init; } = Array.Empty<EventProjection>();
    public long NextSinceSeq { get; init; }
    public bool HasMore { get; init; }
}

/// <summary>单条事件追加意图；CallId 提交时作为 origin_call_id 唯一防重放。</summary>
public sealed record EventAppend
{
    public string Summary { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string CallId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
}

public sealed record EventAppendReceipt
{
    public long Seq { get; init; }
    public string EventId { get; init; } = string.Empty;
    public bool Staged { get; init; } = true;
    public string TurnId { get; init; } = string.Empty;
    public string CallId { get; init; } = string.Empty;
}

/// <summary>
/// 回合作用域 staging：写工具只入内存（零 SQL 写），读工具 = 已提交库 + staging overlay。
/// 从创建持有到 Commit/Discard 的 per-session 信号量保证同一会话回合串行。
/// </summary>
public interface IRoleplayTurnStaging : IDisposable
{
    bool IsStagingEmpty { get; }

    Task<WorldbookQueryProjection> QueryWorldbookAsync(
        WorldbookQuery query,
        CancellationToken ct = default
    );

    Task<WorldbookUpsertReceipt> StageWorldbookUpsertAsync(
        WorldbookUpsert input,
        CancellationToken ct = default
    );

    Task<EventQueryProjection> QueryEventsAsync(EventQuery query, CancellationToken ct = default);

    Task<EventAppendReceipt> StageEventAppendAsync(
        EventAppend input,
        CancellationToken ct = default
    );

    Task CommitAsync(RoleplayTurnCommitInput input, CancellationToken ct = default);

    void Discard();
}
