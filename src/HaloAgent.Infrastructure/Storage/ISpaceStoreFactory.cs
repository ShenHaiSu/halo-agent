namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 空间存储门面的最小形态：由空间实例 id 定位独立库，建库与连接都经门面收口。
/// 工作区空间沿用既有读写链路，本抽象只承载新空间的隔离存储。
/// </summary>
public interface ISpaceStore
{
    string SpaceInstanceId { get; }
    string DbPath { get; }
    string EnsureDatabase();
}

/// <summary>
/// 按空间类型隔离的存储工厂：StorageSubDirectory 指向数据根下的受管子目录，
/// Create 只接受该空间自己的实例 id，避免把不同空间的库混在一起。
/// </summary>
public interface ISpaceStoreFactory
{
    string StorageSubDirectory { get; }
    ISpaceStore Create(string spaceInstanceId);
}
