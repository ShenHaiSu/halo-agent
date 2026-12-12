using HaloAgent.LlmGateway;
using HaloAgent.Services;
using Host.Desktop.Services;

namespace Host.Desktop.LlmGateway.Adapters;

/// <summary>
/// IPromptLastSentStore 宿主适配器：把网关侧 8 字段快照映射到 Services.LastSentPromptSnapshot
/// 后转调 PromptLastSentStore.Record。
/// </summary>
public sealed class HostPromptLastSentStoreAdapter : IPromptLastSentStore
{
    public void Record(string sessionId, GatewayLastSentPromptSnapshot snapshot) =>
        PromptLastSentStore.Record(
            sessionId,
            new LastSentPromptSnapshot
            {
                ReqId = snapshot.ReqId,
                SessionId = snapshot.SessionId,
                WorkspaceId = snapshot.WorkspaceId,
                PrefixHash = snapshot.PrefixHash,
                StableHash = snapshot.StableHash,
                FullHash = snapshot.FullHash,
                CharLength = snapshot.CharLength,
                SentAtUtc = snapshot.SentAtUtc,
            }
        );
}
