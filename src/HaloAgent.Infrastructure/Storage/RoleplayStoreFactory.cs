namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演存储工厂：固定指向数据根的 roleplay 子目录，
/// 每个空间实例生成独立 <see cref="RoleplayStorage"/> 门面。
/// </summary>
public sealed class RoleplayStoreFactory : ISpaceStoreFactory
{
    public const string SubDirectory = "roleplay";

    private readonly RoleplayStorageRoot _root;

    public RoleplayStoreFactory(IStoragePathProvider storage)
        : this(new RoleplayStorageRoot(storage)) { }

    public RoleplayStoreFactory(RoleplayStorageRoot root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
    }

    public string StorageSubDirectory => SubDirectory;

    public ISpaceStore Create(string spaceInstanceId) =>
        new RoleplayStorage(_root, spaceInstanceId);
}
