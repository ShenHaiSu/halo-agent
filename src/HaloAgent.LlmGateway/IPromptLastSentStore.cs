namespace HaloAgent.LlmGateway;

/// <summary>网关侧上轮发送快照（纯 BCL，替代宿主 Services.LastSentPromptSnapshot）。</summary>
public sealed class GatewayLastSentPromptSnapshot
{
    public string ReqId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string WorkspaceId { get; set; } = string.Empty;
    public string PrefixHash { get; set; } = string.Empty;
    public string StableHash { get; set; } = string.Empty;
    public string FullHash { get; set; } = string.Empty;
    public int CharLength { get; set; }
    public string SentAtUtc { get; set; } = string.Empty;
}

public interface IPromptLastSentStore
{
    void Record(string sessionId, GatewayLastSentPromptSnapshot snapshot);
}
