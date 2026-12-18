using System;

namespace HaloAgent.Services.Spaces;

/// <summary>
/// 领域工具策略：白名单名字、独立注册表标识、会话身份绑定与模型禁传参数集合。
/// </summary>
/// <param name="AllowedTools">允许的领域工具精确名字集合。</param>
/// <param name="RegistryKey">独立领域注册表标识，不并入工作区工具注册表与插件通道。</param>
/// <param name="BindSessionIdFromContext">会话身份由回合上下文注入，忽略模型传值。</param>
/// <param name="ForbiddenParams">模型不得提供的参数名集合。</param>
public sealed record DomainToolPolicy(
    IReadOnlyCollection<string> AllowedTools,
    string RegistryKey,
    bool BindSessionIdFromContext,
    IReadOnlyCollection<string> ForbiddenParams
)
{
    /// <summary>独立领域注册表标识。</summary>
    public const string RoleplayRegistryKey = "roleplay-domain-tools";

    /// <summary>角色扮演领域工具的精确名字集合，同时作为对应提示词块键。</summary>
    public static IReadOnlyCollection<string> RoleplayToolNames { get; } =
        Array.AsReadOnly(
            new[]
            {
                "roleplay_worldbook_query",
                "roleplay_worldbook_upsert",
                "roleplay_event_query",
                "roleplay_event_append",
            }
        );

    private static IReadOnlyCollection<string> RoleplayForbiddenParams { get; } =
        Array.AsReadOnly(
            new[]
            {
                "path",
                "workspace_id",
                "session_id",
                "sql",
                "scope",
                "space_instance_id",
                "source",
                "version",
                "turn_id",
                "call_id",
                "origin_turn_id",
                "origin_call_id",
                "origin_source",
                "origin_session_id",
                "setup_complete",
                "card_locked",
                "snapshot_id",
                "snapshot_seq",
                "snapshot_kind",
                "snapshot_source_id",
                "snapshot_content_hash",
                "snapshot_json",
                "provider_id",
                "model_id",
            }
        );

    /// <summary>角色扮演领域工具策略：仅上述四名工具，会话身份由回合上下文注入。</summary>
    public static DomainToolPolicy ForRoleplay() =>
        new(RoleplayToolNames, RoleplayRegistryKey, true, RoleplayForbiddenParams);
}
