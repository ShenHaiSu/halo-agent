using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域工具处理器：编译期固定实现 IToolHandler（供 GetDefinition 复用），但真实执行只走
/// ExecuteDomainAsync——由独立 registry 显式注入服务端身份与回合 staging。
/// workspace ToolContext 绝不承载 roleplay 身份，IToolHandler.ExecuteAsync 不作为领域入口。
/// </summary>
public interface IRoleplayDomainToolHandler : IToolHandler
{
    Task<ToolResult> ExecuteDomainAsync(
        ToolCallDto call,
        RoleplayToolIdentity identity,
        IRoleplayTurnStaging staging,
        CancellationToken ct = default
    );
}

/// <summary>
/// 角色扮演领域工具独立 registry：与 workspace ToolRegistry / MCP 物理隔离，
/// 仅声明并执行编译期固定的四个领域工具。
/// </summary>
public interface IRoleplayDomainToolRegistry
{
    IReadOnlyList<ToolDefinition> GetDefinitions();

    Task<ToolResult> DispatchAsync(
        ToolCallDto call,
        RoleplayToolIdentity identity,
        IRoleplayTurnStaging staging,
        CancellationToken ct = default
    );
}
