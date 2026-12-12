namespace HaloAgent.Tools;

/// <summary>
/// 工具备份目录清理结果：删除文件数与释放字节；失败时权威语义为未清理。
/// Stage 5.2/5.3：原驻 Host.Desktop.Core.Models，随 BackupStore 迁入 HaloAgent.Tools 一并归位（D5：消费端类型不留宿主）。
/// </summary>
public sealed class BackupCleanupResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public long FreedBytes { get; init; }
    public int DeletedCount { get; init; }
    public int FailedCount { get; init; }
    public string? Warning { get; init; }
}
