using System;
using System.Collections.Generic;

namespace HaloAgent.Core.Models;

/// <summary>单个未登记历史库目录的只读诊断项。</summary>
public sealed class OrphanWorkspaceHistoryItem
{
    public string WorkspaceId { get; init; } = string.Empty;
    public string DatabasePath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string DetectedAtUtc { get; init; } = string.Empty;
    public int ConsecutiveFailureCount { get; init; }
    public bool ForceAlert { get; init; }
}

public sealed class OrphanWorkspaceHistorySnoozeEntry
{
    public string SnoozedUntilUtc { get; init; } = string.Empty;
    public int Days { get; init; }
}

public sealed class OrphanWorkspaceHistoryScanResult
{
    public IReadOnlyList<OrphanWorkspaceHistoryItem> Items { get; init; } =
        Array.Empty<OrphanWorkspaceHistoryItem>();
    public IReadOnlyDictionary<string, OrphanWorkspaceHistorySnoozeEntry> Snoozes { get; init; } =
        new Dictionary<string, OrphanWorkspaceHistorySnoozeEntry>();
    public string ScannedAtUtc { get; init; } = string.Empty;
    public string? SkippedReason { get; init; }
}

public sealed class OrphanWorkspaceHistoryDeleteResult
{
    public bool Deleted { get; init; }
    public bool AlreadyAbsent { get; init; }
    public string WorkspaceId { get; init; } = string.Empty;
    public IReadOnlyList<string> FailedPaths { get; init; } = Array.Empty<string>();
    public int ConsecutiveFailureCount { get; init; }
    public bool ForceAlert { get; init; }
    public string? ErrorCode { get; init; }
    public string? Message { get; init; }
}

public sealed class OrphanWorkspaceHistorySnoozeResult
{
    public string WorkspaceId { get; init; } = string.Empty;
    public int Days { get; init; }
    public string SnoozedUntilUtc { get; init; } = string.Empty;
}
