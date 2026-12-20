namespace HaloAgent.Services.Roleplay;

/// <summary>回合内一条待提交的世界书写入（含 staging 期生成的稳定 entry_id 与版本）。</summary>
public sealed record StagedWorldbookWrite
{
    public string EntryId { get; init; } = string.Empty;
    public string? OriginalEntryId { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public int ExpectedVersion { get; init; }
    public int ResultVersion { get; init; }
    public string CallId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
}

/// <summary>回合内一条待提交的事件追加（Seq 为 staging 占位值，提交时事务内分配真实值）。</summary>
public sealed record StagedEventWrite
{
    public string EventId { get; init; } = string.Empty;
    public long Seq { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string CallId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
}

/// <summary>提交器消费的 staging 写入快照：由 staging 在 CommitAsync 内部填充，调用方无需重复传。</summary>
public sealed record RoleplayStagedWrites
{
    public IReadOnlyList<StagedWorldbookWrite> WorldbookWrites { get; init; } =
        Array.Empty<StagedWorldbookWrite>();

    public IReadOnlyList<StagedEventWrite> EventWrites { get; init; } =
        Array.Empty<StagedEventWrite>();

    public bool IsEmpty => WorldbookWrites.Count == 0 && EventWrites.Count == 0;
}

/// <summary>
/// 回合末提交输入：编排层仅提供消息/块/摘要与快照元数据；StagedWrites 由 staging 内部填充。
/// </summary>
public sealed record RoleplayTurnCommitInput
{
    public string SpaceInstanceId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public string? ActiveCardId { get; init; }
    public bool CardLocked { get; init; }
    public bool SetupComplete { get; init; }
    public string? TerminalStatus { get; init; }
    public string? UserMessageId { get; init; }
    public string? AssistantMessageId { get; init; }
    public string? SnapshotTurnId { get; init; }
    public string UserText { get; init; } = string.Empty;
    public string? RequestId { get; init; }
    public int Iteration { get; init; } = 1;
    public string? TurnSummaryJson { get; init; }
    public string AssistantText { get; init; } = string.Empty;
    public string? BlocksJson { get; init; }
    public string? SummaryJson { get; init; }

    /// <summary>由 staging 在 CommitAsync 内填充，调用方不传。</summary>
    public RoleplayStagedWrites StagedWrites { get; init; } = new();
}

/// <summary>提交结果：失败时携带已冻结的结构化错误码。</summary>
public sealed record RoleplayCommitResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? SnapshotId { get; init; }

    public static RoleplayCommitResult Ok(string? snapshotId) =>
        new() { Success = true, SnapshotId = snapshotId };

    public static RoleplayCommitResult Fail(string code, string message) =>
        new()
        {
            Success = false,
            ErrorCode = code,
            ErrorMessage = message
        };
}
