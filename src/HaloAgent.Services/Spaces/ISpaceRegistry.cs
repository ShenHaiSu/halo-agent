namespace HaloAgent.Services.Spaces;

/// <summary>空间定义注册表：按空间类型取定义，未知类型回退工作台。</summary>
public interface ISpaceRegistry
{
    ISpaceDefinition Get(SpaceKind kind);
}
