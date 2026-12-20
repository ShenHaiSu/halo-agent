using System.Threading.Tasks;

namespace HaloAgent.Bridge.Contracts;

/// <summary>
/// 空间会话桥契约：仅冻结 6 个桥方法与 DTO 形状，宿主实现与编排在后续阶段落地。
/// 所有方法返回 Task&lt;BridgeResponse&lt;T&gt;&gt;（禁同步阻塞）；DTO 属性经 HaloJsonOptions 序列化为 camelCase。
/// </summary>
public interface ISpaceSessionBridge
{
    Task<BridgeResponse<SpaceInstanceDto>> CreateSpaceSession(SpaceSessionCreateRequest request);

    Task<BridgeResponse<SpaceInstanceDto[]>> ListSpaceSessions();

    Task<BridgeResponse<SpaceConfigDto>> GetSpaceConfig(string sessionId);

    Task<BridgeResponse<SpaceConfigDto>> SaveSpaceConfig(SaveSpaceConfigRequest request);

    Task<BridgeResponse<SpacePromptPreviewDto>> PreviewSpacePrompt(
        PreviewSpacePromptRequest request
    );

    Task<BridgeResponse<SpaceBranchResult>> BranchSpaceSession(BranchSpaceSessionRequest request);

    /// <summary>导入角色卡：后端弹出文件选择器，读取并解析 PNG/JSON 角色卡，返回预览结果。</summary>
    Task<BridgeResponse<CardPreviewDto>> ImportRoleplayCard();
}

/// <summary>空间会话实例摘要（列表/创建返回）。</summary>
public sealed class SpaceInstanceDto
{
    public string SessionId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public bool SetupComplete { get; init; }
    public bool CardLocked { get; init; }
    public string? ActiveCardId { get; init; }
    public string CreatedAtUtc { get; init; } = string.Empty;
    public string UpdatedAtUtc { get; init; } = string.Empty;
}

/// <summary>创建空间会话请求：可选初始卡（已解析卡标识或导入卡 JSON）。</summary>
public sealed class SpaceSessionCreateRequest
{
    public string? Title { get; init; }
    public string? CardId { get; init; }
    public string? CardJson { get; init; }
}

/// <summary>空间配置快照：卡、世界书顺序、运行态与模型绑定。</summary>
public sealed class SpaceConfigDto
{
    public string SessionId { get; init; } = string.Empty;
    public bool SetupComplete { get; init; }
    public bool CardLocked { get; init; }
    public string? ActiveCardId { get; init; }
    public RoleplayCardMetadataDto? CardMetadata { get; init; }
    public string[] WorldbookOrder { get; init; } = System.Array.Empty<string>();
    public string StateJson { get; init; } = string.Empty;
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public string UpdatedAtUtc { get; init; } = string.Empty;
}

/// <summary>角色卡可编辑元数据（不进提示词，独立于共享卡行）。</summary>
public sealed class RoleplayCardMetadataDto
{
    public string? DisplayName { get; init; }
    public string? AvatarRef { get; init; }
    public string[] Tags { get; init; } = System.Array.Empty<string>();
    public string? Note { get; init; }
}

/// <summary>保存空间配置请求：只提交允许写的字段，锁定态由服务端裁决。</summary>
public sealed class SaveSpaceConfigRequest
{
    public string SessionId { get; init; } = string.Empty;
    public string? ActiveCardId { get; init; }
    public RoleplayCardMetadataDto? CardMetadata { get; init; }
    public string[]? WorldbookOrder { get; init; }
    public bool? SetupComplete { get; init; }
}

/// <summary>提示词预览请求：可用待导入卡覆盖当前配置做预览，不落盘。</summary>
public sealed class PreviewSpacePromptRequest
{
    public string SessionId { get; init; } = string.Empty;
    public string? CardJson { get; init; }
    public string[]? WorldbookOrder { get; init; }
}

/// <summary>提示词预览结果：拼装文本 + 缺失配置段 + 是否可发送。</summary>
public sealed class SpacePromptPreviewDto
{
    public string Prompt { get; init; } = string.Empty;
    public string[] Missing { get; init; } = System.Array.Empty<string>();
    public bool Ready { get; init; }
}

/// <summary>分支空间会话请求：以某条锚点消息所属回合末快照为新会话起点。</summary>
public sealed class BranchSpaceSessionRequest
{
    public string SessionId { get; init; } = string.Empty;
    public string AnchorMessageId { get; init; } = string.Empty;
    public string? Title { get; init; }
}

/// <summary>分支结果：新会话标识 + 锚点快照溯源 + 物化摘要。</summary>
public sealed class SpaceBranchResult
{
    public string SessionId { get; init; } = string.Empty;
    public string SourceSessionId { get; init; } = string.Empty;
    public string? AnchorSnapshotId { get; init; }
    public string? AnchorTurnId { get; init; }
    public int SnapshotCount { get; init; }
    public string? CardDisplayName { get; init; }
    public int WorldbookCount { get; init; }
    public int EventCount { get; init; }
    public string FrozenAtUtc { get; init; } = string.Empty;
}

/// <summary>角色卡导入预览结果：只承载摘要，绝不产出卡标识（坏卡不得落到 activeCardId）。</summary>
public sealed class CardPreviewDto
{
    public bool Ok { get; init; }
    public string? Reason { get; init; }
    public string? Name { get; init; }
    public Dictionary<string, string>? PersonalityFields { get; init; }
}
