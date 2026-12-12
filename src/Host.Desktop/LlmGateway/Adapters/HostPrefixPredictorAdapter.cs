using System;
using System.Collections.Generic;
using System.Linq;
using HaloAgent.Core.Models;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using Host.Desktop.Services;

namespace Host.Desktop.LlmGateway.Adapters;

/// <summary>
/// IPrefixPredictor 宿主适配器：Predict 内部组合 BuildSnapshot→TrackRequest，
/// 异常吞掉返回 (null, 0, "-")，与 LlmGatewayClient 原逻辑等价；其余方法直转 PrefixCachePredictor。
/// </summary>
public sealed class HostPrefixPredictorAdapter : IPrefixPredictor
{
    public (double? predictedHit, int predictedCached, string divergenceBlock) Predict(
        string? systemPrompt,
        IReadOnlyList<UnifiedChatMessage>? messages,
        IReadOnlyList<GatewayToolDefinition>? tools,
        string? sessionHash,
        string? sessionId
    )
    {
        double? predictedHit = null;
        int predictedCached = 0;
        string divergenceBlock = "-";
        try
        {
            var snapshot = PrefixCachePredictor.BuildSnapshot(
                systemPrompt,
                messages,
                ToHostTools(tools)
            );
            (predictedHit, predictedCached, divergenceBlock) = PrefixCachePredictor.TrackRequest(
                sessionHash,
                sessionId,
                snapshot
            );
        }
        catch
        {
            /* 预测永不阻塞主链路 */
        }
        return (predictedHit, predictedCached, divergenceBlock);
    }

    public (string stable, string ephemeral) SplitSystem(string? prompt) =>
        PrefixCachePredictor.SplitSystem(prompt);

    public (string pre, string skill, string memory) SplitStableSystem(string? stable) =>
        PrefixCachePredictor.SplitStableSystem(stable);

    public void RecordActual(
        string? sessionHash,
        string? sessionId,
        int inputTokens,
        int cachedTokens
    ) => PrefixCachePredictor.RecordActual(sessionHash, sessionId, inputTokens, cachedTokens);

    private static IReadOnlyList<UnifiedToolDefinition>? ToHostTools(
        IReadOnlyList<GatewayToolDefinition>? tools
    ) =>
        tools
            ?.Select(t =>
                UnifiedToolDefinition.Create(t.Name, t.Description, t.ParametersSchemaJson)
            )
            .ToList();
}
