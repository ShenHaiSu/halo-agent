namespace Host.Desktop.Core.Models;

/// <summary>文件备份清理范围。按「过期」与「孤儿」两个正交维度组合，不提供隐式全量。</summary>
public enum FileBackupCleanupScope
{
    /// <summary>只清超过保留天数的备份（默认）。</summary>
    Expired = 0,

    /// <summary>只清孤儿目录（工作区或会话已不存在）。</summary>
    Orphan = 1,

    /// <summary>过期 + 孤儿（仍不含保留窗口内的活跃备份）。</summary>
    ExpiredAndOrphan = 2,
}

/// <summary>清理请求。retentionDays 仅对 Expired / ExpiredAndOrphan 生效。</summary>
public sealed class FileBackupCleanupRequest
{
    public FileBackupCleanupScope Scope { get; init; } = FileBackupCleanupScope.Expired;
    public int RetentionDays { get; init; } = 30;
    public bool DryRun { get; init; } = true;
}

/// <summary>一次清理的结果。dry-run 与真删共用同一结构，便于 UI 先预览再确认。</summary>
public sealed class FileBackupCleanupReport
{
    /// <summary>是否只统计不删。</summary>
    public bool DryRun { get; init; }

    /// <summary>生效的清理范围（wire 为小驼峰）。</summary>
    public FileBackupCleanupScope Scope { get; init; }

    /// <summary>生效的保留天数（Orphan 时为 0）。</summary>
    public int RetentionDays { get; init; }

    /// <summary>扫描到的 .bak 文件总数（含未命中）。</summary>
    public int ScannedFiles { get; init; }

    /// <summary>扫描到的 .bak 总字节数。</summary>
    public long ScannedBytes { get; init; }

    /// <summary>命中清理条件的文件数（dry-run 时 = 将要删除的数量）。</summary>
    public int MatchedFiles { get; init; }

    /// <summary>命中清理条件的字节数（dry-run 时 = 将要释放的字节）。</summary>
    public long MatchedBytes { get; init; }

    /// <summary>实际删除成功的文件数（dry-run 恒为 0）。</summary>
    public int DeletedFiles { get; init; }

    /// <summary>实际释放的字节数（dry-run 恒为 0）。</summary>
    public long FreedBytes { get; init; }

    /// <summary>删除失败的条目数（占用/权限），不中断整轮。</summary>
    public int FailedEntries { get; init; }

    /// <summary>被判定为孤儿并清理的目录数。</summary>
    public int RemovedOrphanDirs { get; init; }

    /// <summary>清理后变空并回收的目录数。</summary>
    public int RemovedEmptyDirs { get; init; }

    /// <summary>非致命告警（如索引重建失败），不阻断主流程。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
