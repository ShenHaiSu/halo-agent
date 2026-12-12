using HaloAgent.Core.Models;
using HaloAgent.LlmGateway;
using HaloAgent.Services;
using Host.Desktop.Services;

namespace Host.Desktop.LlmGateway.Adapters;

/// <summary>ITokenBudgetEstimator 宿主适配器：三方法直转 TokenBudgetService 静态实现。</summary>
public sealed class HostTokenBudgetAdapter : ITokenBudgetEstimator
{
    public int EstimateTokens(string? text) => TokenBudgetService.EstimateTokens(text);

    public int EstimateMessageTokens(UnifiedChatMessage message) =>
        TokenBudgetService.EstimateMessageTokens(message);

    public (int live, int omitted) CountMessageImages(UnifiedChatMessage? message) =>
        TokenBudgetService.CountMessageImages(message);
}
