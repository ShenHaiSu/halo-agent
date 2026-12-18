using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Spaces;

/// <summary>
/// 空间定义：身份、能力声明、可选存储工厂与前置门禁。
/// 门禁只消费已打开的连接，不自行建库、不写库；连接缺失或读库异常一律 fail-closed。
/// </summary>
public interface ISpaceDefinition
{
    SpaceKind Kind { get; }

    SpaceCapabilities Capabilities { get; }

    ISpaceStoreFactory? StoreFactory { get; }

    SpacePreflightResult ValidatePreflight(SqliteConnection? connection, string sessionId);
}
