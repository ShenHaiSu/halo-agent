using HaloAgent.Core.Models;

namespace HaloAgent.LlmGateway;

public interface ITokenBudgetEstimator
{
    int EstimateTokens(string? text);
    int EstimateMessageTokens(UnifiedChatMessage message);
    (int live, int omitted) CountMessageImages(UnifiedChatMessage? message);
}
