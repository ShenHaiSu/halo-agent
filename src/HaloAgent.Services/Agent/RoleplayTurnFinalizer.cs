using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Roleplay;

namespace HaloAgent.Services;

/// <summary>
/// roleplay 回合末的 staging 固化接线：成功终态单事务提交，其余终态丢弃。
/// 仅 roleplay（ctx.DomainTools != null）生效；coding 回合零影响。
/// </summary>
public sealed partial class AgentOrchestrator
{
    private static readonly JsonSerializerOptions CommitJsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    /// <summary>
    /// 回合成功末把 assistant 消息、blocks、staging 写入与快照在单事务内固化。
    /// 提交失败返回 false（staging 内部已丢弃，零落盘零快照），调用方据此判失败。
    /// </summary>
    private async Task<bool> CommitRoleplayTurnAsync(TurnContext ctx)
    {
        if (ctx.DomainTools == null || ctx.RoleplayStaging == null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(ctx.SpaceInstanceId) || _roleplayStorageRoot == null)
        {
            return false;
        }

        var storage = new RoleplayStorage(_roleplayStorageRoot, ctx.SpaceInstanceId);
        int? setupComplete = await storage
            .ReadSetupCompleteAsync(ctx.SessionId)
            .ConfigureAwait(false);
        int? cardLocked = await storage.ReadCardLockedAsync(ctx.SessionId).ConfigureAwait(false);
        string? activeCardId = await storage
            .ReadActiveCardIdAsync(ctx.SessionId)
            .ConfigureAwait(false);
        if (setupComplete != 1)
        {
            return false;
        }

        int iteration =
            ctx.TimelineLog.Count == 0 ? 1 : ctx.TimelineLog.Max(block => block.Iteration);
        var finalized = TimelineFinalizer.Finalize(ctx, iteration, false);
        string blocksJson;
        string summaryJson;
        try
        {
            blocksJson = JsonSerializer.Serialize(finalized.Blocks, CommitJsonOptions);
            summaryJson = JsonSerializer.Serialize(finalized.Turn, CommitJsonOptions);
        }
        catch
        {
            return false;
        }

        string? assistantMessageId = null;
        try
        {
            var messages = await _sessionService
                .GetSessionMessagesAsync(ctx.WorkspaceId, ctx.SessionId)
                .ConfigureAwait(false);
            assistantMessageId = messages
                .LastOrDefault(message =>
                    string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                )
                ?.Id;
        }
        catch
        {
            // 独立库仍可生成消息标识；锚点元数据不会影响 staging 提交。
        }

        var input = new RoleplayTurnCommitInput
        {
            SpaceInstanceId = ctx.SpaceInstanceId,
            SessionId = ctx.SessionId,
            TurnId = ctx.RoleplayIdentity?.TurnId ?? string.Empty,
            ProviderId = ctx.Provider?.Id ?? string.Empty,
            ModelId = ctx.Model?.Id ?? string.Empty,
            ActiveCardId = activeCardId,
            CardLocked = cardLocked == 1,
            SetupComplete = true,
            TerminalStatus = "Completed",
            UserMessageId = ctx.UserMessage?.Id,
            AssistantMessageId = assistantMessageId,
            SnapshotTurnId = finalized.Turn.TurnId,
            UserText = ctx.UserText ?? string.Empty,
            RequestId = ctx.TurnRequestId,
            Iteration = iteration,
            TurnSummaryJson = summaryJson,
            AssistantText = ctx.LlmText ?? string.Empty,
            BlocksJson = blocksJson,
            SummaryJson = summaryJson,
        };

        try
        {
            await ctx.RoleplayStaging.CommitAsync(input).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>丢弃尚未提交的回合暂存；提交成功后调用无副作用。</summary>
    private static void DiscardRoleplayTurn(TurnContext ctx)
    {
        if (ctx.DomainTools != null)
        {
            ctx.RoleplayStaging?.Discard();
        }
    }
}
