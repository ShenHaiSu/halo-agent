namespace HaloAgent.Services.Spaces;

/// <summary>
/// 空间能力声明：通用工具策略、领域工具白名单、提示词块键、默认视图、前置门禁与配置段。
/// </summary>
public sealed record SpaceCapabilities(
    ToolPolicyKind ToolPolicy,
    IReadOnlyCollection<string> DomainTools,
    IReadOnlyCollection<string> PromptBlockKeys,
    ViewKey ViewKey,
    bool RequiresPreflight,
    IReadOnlyCollection<ConfigSectionKey> ConfigSectionKeys
);
