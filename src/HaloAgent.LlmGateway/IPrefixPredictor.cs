using System.Collections.Generic;
using HaloAgent.Core.Models;

namespace HaloAgent.LlmGateway;

/// <summary>
/// 网关侧工具描述符消费端视图（D5）：宿主 Host.Desktop.LlmGateway.Models.UnifiedToolDefinition 不外泄。
/// ParametersSchemaJson 携带原始 JSON Schema 文本，宿主适配器据此重建宿主工具描述符。
/// </summary>
public sealed class GatewayToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ParametersSchemaJson { get; set; } = "{}";
}

/// <summary>
/// 前缀缓存预测消费端视图。宿主适配器内部组合 BuildSnapshot+TrackRequest，宿主嵌套 PrefixSnapshot/PrefixBlock 不外泄。
/// </summary>
public interface IPrefixPredictor
{
    (double? predictedHit, int predictedCached, string divergenceBlock) Predict(
        string? systemPrompt,
        IReadOnlyList<UnifiedChatMessage>? messages,
        IReadOnlyList<GatewayToolDefinition>? tools,
        string? sessionHash,
        string? sessionId
    );
    (string stable, string ephemeral) SplitSystem(string? prompt);
    (string pre, string skill, string memory) SplitStableSystem(string? stable);
    void RecordActual(string? sessionHash, string? sessionId, int inputTokens, int cachedTokens);
}
