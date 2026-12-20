using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;

namespace HaloAgent.Services.Roleplay;

/// <summary>快照恢复使用的世界书运行态项。</summary>
public sealed record RoleplaySnapshotWorldbookItem
{
    public string EntryId { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public string? Content { get; init; }
    public bool Enabled { get; init; } = true;
    public int Order { get; init; }
    public int Version { get; init; } = 1;
    public string? Source { get; init; }
    public string? CardId { get; init; }
    public string? UpdatedUtc { get; init; }
}

/// <summary>快照恢复使用的事件运行态项。</summary>
public sealed record RoleplaySnapshotEventItem
{
    public string? EventId { get; init; }
    public string? HappenedUtc { get; init; }
    public long Seq { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? Tag { get; init; }
    public string? Source { get; init; }
    public string? OriginTurnId { get; init; }
    public string? OriginCallId { get; init; }
}

/// <summary>快照 state_json 的显式字段白名单表达。</summary>
public sealed record RoleplaySnapshotState
{
    public List<RoleplaySnapshotWorldbookItem> Worldbook { get; init; } = new();
    public List<RoleplaySnapshotEventItem> Events { get; init; } = new();
    public bool SetupComplete { get; init; }
    public bool CardLocked { get; init; }
    public string? ActiveCardId { get; init; }
    public string? CardFingerprint { get; init; }
    public string? SourceSessionId { get; init; }
    public string? SourceTurnId { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
}

/// <summary>锚点解析结果；失败时不返回可恢复快照。</summary>
public sealed record RoleplaySnapshotAnchorResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? SpaceInstanceId { get; init; }
    public RoleplaySnapshotRecord? Snapshot { get; init; }
    public string? AnchorTurnId { get; init; }
    public int SnapshotCount { get; init; }

    public static RoleplaySnapshotAnchorResult Ok(
        string spaceInstanceId,
        RoleplaySnapshotRecord snapshot,
        string? anchorTurnId,
        int snapshotCount
    ) =>
        new()
        {
            Success = true,
            SpaceInstanceId = spaceInstanceId,
            Snapshot = snapshot,
            AnchorTurnId = anchorTurnId,
            SnapshotCount = snapshotCount,
        };

    public static RoleplaySnapshotAnchorResult Fail(string code, string message) =>
        new() { ErrorCode = code, ErrorMessage = message };
}

/// <summary>显式恢复请求：来源位置与快照由服务端解析，新会话标识由服务端生成。</summary>
public sealed record RoleplaySnapshotRestoreRequest
{
    public string? SpaceInstanceId { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public string SnapshotId { get; init; } = string.Empty;
    public string? AnchorMessageId { get; init; }
    public string? Title { get; init; }
}

/// <summary>分支/恢复统一操作结果，桥层只负责映射冻结 DTO。</summary>
public sealed record RoleplaySnapshotOperationResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public SpaceBranchResult? Branch { get; init; }

    public static RoleplaySnapshotOperationResult Ok(SpaceBranchResult branch) =>
        new() { Success = true, Branch = branch };

    public static RoleplaySnapshotOperationResult Fail(string code, string message) =>
        new() { ErrorCode = code, ErrorMessage = message };
}
