using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Core.Results;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Services.Agent;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;

namespace HaloAgent.Services;

/// <summary>need21-B03: 调度器（超时包装 + 流水线装配：Setup→Request→Call→Persist→Decide→Exec）。</summary>
public sealed partial class AgentOrchestrator
{
    /// <summary>单轮最大时间解析：0=无限时间（返回 0，调用方跳过 CTS）；有限值钳制到 [Min, Max=600000即10min]。</summary>
    private int ResolveTurnTimeoutMs()
    {
        try
        {
            if (_agentConfigService != null)
            {
                int v = _agentConfigService.GetInternal().TurnTimeoutMs;
                if (v == 0)
                    return 0;
                if (v < 0)
                    return AgentDefaults.TurnTimeoutMs;
                return Math.Clamp(
                    v,
                    AgentDefaults.TurnTimeoutMinMs,
                    AgentDefaults.TurnTimeoutMaxMs
                );
            }
        }
        catch
        { /* 配置读取失败回默认不断会话 */
        }
        return AgentDefaults.TurnTimeoutMs;
    }

    private static string TurnTimeoutMessage(int ms) =>
        $"本轮执行超过总体超时（{ms / 1000}s）已终止，已落盘片段予以保留；长任务请拆小步后继续，或到设置与诊断中心·智能体行为调整单轮最大时间（默认 600000 即 10min/600s，0=无限时间）。";

    private async Task<AgentTurnResult> RunAgentTurnCoreAsync(
        string workspaceId,
        string sessionId,
        string userText,
        TurnCancellation tokens,
        string? providerId = null,
        string? modelId = null,
        string? turnRequestId = null
    )
    {
        var prep = await PrepareTurnAsync(
                workspaceId,
                sessionId,
                userText,
                providerId,
                modelId,
                tokens,
                turnRequestId
            )
            .ConfigureAwait(false);
        if (prep.Terminal != null)
            return prep.Terminal;
        var ctx = prep.Ctx!;
        int currentIteration = 0;
        try
        {
            // ReAct 循环：无限模式只由取消或模型停手结束。
            for (
                int iteration = 1;
                ctx.EffectiveMax <= 0 || iteration <= ctx.EffectiveMax;
                iteration++
            )
            {
                currentIteration = iteration;

                // 200 的倍数轮阈值阻塞询问（仅子代理角色触发，subMaxIter >= 200 时才拦截）
                if (
                    string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase)
                    && MaxIterations >= 200
                    && iteration % 200 == 0
                )
                {
                    var decision = await RequestUserDecisionAtThresholdAsync(
                            ctx.SessionId,
                            iteration,
                            ctx.CancellationToken
                        )
                        .ConfigureAwait(false);
                    switch (decision)
                    {
                        case ThresholdDecision.Continue:
                            // 继续不做任何干扰，本轮正常执行，下次将在下一个 200 的倍数轮再次询问
                            break;
                        case ThresholdDecision.SoftStop:
                        case ThresholdDecision.Timeout:
                            return await FinalizeSubWithSoftStopAsync(ctx, iteration);
                        case ThresholdDecision.HardStop:
                            SetSubTerminateReason("hard_stop_200_iterations");
                            return AgentTurnResult.Cancelled(iteration, ctx.ToolExecutions);
                    }
                }

                var (headOutcome, batch) = await BuildRequestAsync(
                        ctx,
                        iteration,
                        workspaceId,
                        sessionId,
                        tokens
                    )
                    .ConfigureAwait(false);
                if (headOutcome.Terminal != null)
                    return headOutcome.Terminal;
                var request = batch!.Request;

                var (callOutcome, streamState) = await CallAsync(
                        ctx,
                        iteration,
                        workspaceId,
                        sessionId,
                        request,
                        tokens
                    )
                    .ConfigureAwait(false);
                if (callOutcome.Terminal != null)
                    return callOutcome.Terminal;
                var pendingTools = streamState!.PendingTools;
                var toolOrder = streamState.ToolOrder;
                // 汇总 AssistantMessage 并持久化
                var persistOutcome = await PersistAssistantAsync(
                        ctx,
                        iteration,
                        workspaceId,
                        sessionId,
                        pendingTools,
                        toolOrder,
                        tokens
                    )
                    .ConfigureAwait(false);
                if (persistOutcome.Terminal != null)
                    return persistOutcome.Terminal;
                var (decideOutcome, proceedToDispatch) = await DecideAsync(
                        ctx,
                        iteration,
                        workspaceId,
                        sessionId,
                        tokens
                    )
                    .ConfigureAwait(false);
                if (decideOutcome.Terminal != null)
                    return decideOutcome.Terminal;
                if (!proceedToDispatch)
                    continue;
                var execOutcome = await ExecToolsAsync(
                        ctx,
                        iteration,
                        workspaceId,
                        sessionId,
                        tokens
                    )
                    .ConfigureAwait(false);
                if (execOutcome.Terminal != null)
                    return execOutcome.Terminal;
            }

            // 理论不可达（有限循环内 iteration>=ctx.EffectiveMax 即返回；无限循环内必 return），兜底截断
            PublishTurnEvent(
                sessionId,
                "TurnTruncated",
                new
                {
                    iterations = ctx.EffectiveMax,
                    ctx.ToolExecutions,
                    maxIterations = ctx.EffectiveMax
                }
            );
            UsageRecorder.Flush(_usageMetrics, ctx.UsageRows, sessionId, workspaceId);
            await MarkTimelineTurnEndedAsync(ctx, TimelineTurnStatus.Truncated)
                .ConfigureAwait(false);
            return AgentTurnResult.Truncated(ctx.EffectiveMax, ctx.ToolExecutions);
        }
        catch (OperationCanceledException) when (ctx.UserMessage != null)
        {
            await FinalizeCancelledTurnAsync(
                    ctx,
                    sessionId,
                    Math.Max(currentIteration, 1),
                    "unhandled-cancel"
                )
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            // roleplay：任何失败/取消/截断/异常终态都丢弃未提交暂存（零落盘零快照）。
            // 成功终态已在 DecideAsync 提交，Discard 对已提交 staging 幂等无副作用。
            DiscardRoleplayTurn(ctx);
        }
    }

    /// <summary>子代理 200 轮阈值决策结果。</summary>
    private enum ThresholdDecision
    {
        Continue,
        SoftStop,
        HardStop,
        Timeout
    }

    /// <summary>向用户发起 200 的倍数轮阈值阻塞询问，等待 30s 用户决策或超时。</summary>
    private async Task<ThresholdDecision> RequestUserDecisionAtThresholdAsync(
        string subSessionId,
        int iteration,
        CancellationToken ct
    )
    {
        var questions = new List<AskUserQuestion>
        {
            new AskUserQuestion
            {
                Id = "sub_200_iter_decision",
                Question = $"子代理已运行 {iteration} 轮，是否继续？",
                Options = new List<AskUserOption>
                {
                    new AskUserOption { Label = "继续不做任何干扰", Description = "子代理继续当前轮次，不中断" },
                    new AskUserOption
                    {
                        Label = "中断，总结收尾",
                        Description = "软中断，向子代理发送总结指令，任务临时终止，mainAgent 可自行决策后续"
                    },
                    new AskUserOption { Label = "中断，硬掐断", Description = "直接掐断子代理进程" }
                },
                MultiSelect = false,
                AllowCustom = true,
                Default = "中断，总结收尾"
            }
        };

        var (created, ticketId, _conflictTicket) = AskUserGate.TryCreate(
            subSessionId,
            $"sub_200_iter_{iteration}",
            questions,
            30
        );
        if (!created)
            return ThresholdDecision.Timeout;

        AskUserGate.PublishRequested(
            subSessionId,
            ticketId,
            $"sub_200_iter_{iteration}",
            questions
        );

        var pending = AskUserGate.GetPending(subSessionId);
        if (pending == null)
            return ThresholdDecision.Timeout;

        try
        {
            var result = await pending.Tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            if (result.Outcome == "submitted")
            {
                var selected = ParseSelectedOption(result.AnswersJson);
                if (string.Equals(selected, "中断，硬掐断", StringComparison.Ordinal))
                    return ThresholdDecision.HardStop;
                // "继续不做任何干扰" 或 "中断，总结收尾"（含默认）
                return string.Equals(selected, "继续不做任何干扰", StringComparison.Ordinal)
                    ? ThresholdDecision.Continue
                    : ThresholdDecision.SoftStop;
            }
            return ThresholdDecision.Timeout;
        }
        catch (OperationCanceledException)
        {
            return ThresholdDecision.Timeout;
        }
    }

    private static string? ParseSelectedOption(string answersJson)
    {
        if (string.IsNullOrWhiteSpace(answersJson))
            return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(answersJson);
            var root = doc.RootElement;
            if (
                root.TryGetProperty("answers", out var answers)
                && answers.ValueKind == System.Text.Json.JsonValueKind.Array
            )
            {
                foreach (var ans in answers.EnumerateArray())
                {
                    if (
                        ans.TryGetProperty("selected", out var sel)
                        && sel.ValueKind == System.Text.Json.JsonValueKind.Array
                    )
                    {
                        foreach (var s in sel.EnumerateArray())
                            return s.GetString();
                    }
                }
            }
        }
        catch
        { /* 解析失败返回 null，视为未选择 */
        }
        return null;
    }

    /// <summary>软中断收尾：向子会话历史追加固定模板 user 消息，返回 Truncated。</summary>
    private Task<AgentTurnResult> FinalizeSubWithSoftStopAsync(TurnContext ctx, int iteration)
    {
        try
        {
            var summary = new System.Text.StringBuilder();
            summary.AppendLine("【系统通知】本子代理已达到第 " + iteration + " 轮软阈值（200 的倍数轮）。");
            summary.AppendLine("请立即停止新的工具调用与推理循环，对已有进度与未完成任务进行总结报告。");
            summary.AppendLine("总结结果将转交给 mainAgent 进行后续判定与执行。");
            summary.AppendLine("剩余轮次数量不乐观，请直接完成报告。");

            var userMsg = UnifiedChatMessage.User(summary.ToString());
            ctx.History.Add(userMsg);
            ctx.RequestMessages.Add(userMsg);
        }
        catch
        { /* 消息追加失败不阻断软中断 */
        }

        return Task.FromResult(AgentTurnResult.Truncated(iteration, ctx.ToolExecutions));
    }
}
