using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演读写门面：所有 roleplay 库访问只经此类型，构造期锁定空间实例身份，
/// 非 roleplay 前缀的实例 id 立即拒绝，避免误写工作区库。
/// </summary>
public sealed class RoleplayStorage : ISpaceStore
{
    private readonly RoleplayStorageRoot _root;

    public RoleplayStorage(RoleplayStorageRoot root, string spaceInstanceId)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        SpaceInstanceId = RoleplayWorkspaceScope.EnsureWorkspaceId(spaceInstanceId);
    }

    public string SpaceInstanceId { get; }

    public string DbPath => _root.GetDbPath(SpaceInstanceId);

    public string EnsureDatabase() => _root.EnsureDatabase(SpaceInstanceId);

    public SqliteConnection OpenConnection() => _root.OpenConnection(SpaceInstanceId);
}
