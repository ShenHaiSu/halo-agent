using System;
using System.Text.Json;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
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

        string blocksJson = "[]";
        try
        {
            blocksJson = JsonSerializer.Serialize(ctx.TimelineLog, CommitJsonOptions);
        }
        catch
        {
            blocksJson = "[]";
        }

        var input = new RoleplayTurnCommitInput
        {
            SpaceInstanceId = ctx.SpaceInstanceId ?? string.Empty,
            SessionId = ctx.SessionId,
            TurnId = ctx.RoleplayIdentity?.TurnId ?? string.Empty,
            ProviderId = ctx.Provider?.Id ?? string.Empty,
            ModelId = ctx.Model?.Id ?? string.Empty,
            ActiveCardId = null,
            CardLocked = false,
            SetupComplete = true,
            AssistantText = ctx.LlmText ?? string.Empty,
            BlocksJson = blocksJson,
            SummaryJson = null,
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
