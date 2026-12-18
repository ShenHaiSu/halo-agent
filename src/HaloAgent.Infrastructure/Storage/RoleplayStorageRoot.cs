using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演独立库的根目录引导：路径解析、建库与短连接策略集中在此。
/// 连接均为短生命周期，用完即关；不持有跨会话长连接，不改动工作区库。
/// </summary>
public sealed class RoleplayStorageRoot
{
    private readonly IStoragePathProvider _storage;

    public RoleplayStorageRoot(IStoragePathProvider storage)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    public IStoragePathProvider Storage => _storage;

    public string RoleplayDirectory => _storage.RoleplayDirectory;

    /// <summary>空间实例 id 经前缀断言后解析为独立库路径。</summary>
    public string GetDbPath(string rpWs) =>
        _storage.GetRoleplayDbPath(RoleplayWorkspaceScope.EnsureWorkspaceId(rpWs));

    /// <summary>建独立库：建目录、开 WAL、写版本 1；已有库版本不符时由 Schema 拒绝。</summary>
    public string EnsureDatabase(string rpWs)
    {
        string dbPath = GetDbPath(rpWs);
        string? dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var conn = OpenConnection(rpWs);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
        }

        RoleplayHistorySchema.EnsureSchema(conn);
        return dbPath;
    }

    /// <summary>打开独立库短连接：与工作区库同一套连接参数，不引入长连接。</summary>
    public SqliteConnection OpenConnection(string rpWs) =>
        SessionHistoryDb.OpenConnection(GetDbPath(rpWs));
}
