using System.Linq;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Infrastructure.Storage;

/// <summary>一次清理的扫描结果载体：报告 + 按会话目录分组的已删文件名（供调用方重建索引）。</summary>
internal sealed class FileBackupSweepResult
{
    public FileBackupCleanupReport Report { get; init; } = new();

    /// <summary>会话目录 → 已删除的 .bak 文件名集合（供 RebuildIndex）。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DeletedBySessionDir { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>所有会话目录已删除的 .bak 文件名聚合（单目录特化场景直接取用）。</summary>
    public IReadOnlyList<string> DeletedBakNames =>
        DeletedBySessionDir.Values.SelectMany(names => names).ToList();
}
