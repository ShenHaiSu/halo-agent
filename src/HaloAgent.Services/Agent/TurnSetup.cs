using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Core.Models;
using HaloAgent.Core.Results;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using HaloAgent.Services.Roleplay;
using HaloAgent.Services.Spaces;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;

namespace HaloAgent.Services;

/// <summary>
/// need21-B03: 轮首准备阶段（原 RunAgentTurnCoreAsync 顶部 214-573 行整体搬迁）。
/// 校验→愈合→append user→快照→systemPrompt→账单/配置快照→激活集；终端直接返回。
/// </summary>
public sealed partial class AgentOrchestrator
{
    private async Task<TurnPrepared> PrepareTurnAsync(
        string workspaceId,
        string sessionId,
        string userText,
        string? providerId,
        string? modelId,
        TurnCancellation tokens,
        string? turnRequestId = null
    )
    {
        TurnPrepared End(AgentTurnResult t) => new() { Terminal = t };
        if (tokens.Linked.IsCancellationRequested)
        {
            PublishTurnEvent(
                sessionId,
                "TurnCancelled",
                new
                {
                    reason = "cancelled-before-start",
                    userMessagePersisted = false,
                    timelineFinalized = false,
                }
            );
            return End(AgentTurnResult.Cancelled(0, 0));
        }
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return End(AgentTurnResult.Failed("INVALID_SESSION", "工作区 ID 与会话 ID 不能为空"));
        if (string.IsNullOrWhiteSpace(userText))
            return End(AgentTurnResult.Failed("EMPTY_PROMPT", "用户输入不能为空"));
        var ctx = new TurnContext
        {
            WorkspaceId = workspaceId,
            SessionId = sessionId,
            UserText = userText,
            ProviderId = providerId,
            ModelId = modelId,
            CancellationToken = tokens.Linked,
            TurnRequestId = string.IsNullOrWhiteSpace(turnRequestId)
                ? string.Empty
                : turnRequestId.Trim(),
        };
        // 会话类型真相源为 scope（workspaceId 前缀），不读也不改 SessionMetadata.Mode。
        // 解析异常一律按工作台处理，绝不把 roleplay 身份泄漏进 coding 路径。
        try
        {
            if (RoleplayWorkspaceScope.TryDecodeWorkspaceId(workspaceId, out string rpWs))
            {
                ctx.SpaceKind = SpaceKind.Roleplay;
                ctx.SpaceInstanceId = rpWs;
            }
        }
        catch
        {
            ctx.SpaceKind = SpaceKind.Workbench;
            ctx.SpaceInstanceId = null;
        }
        try
        {
            ctx.Workspace = await _sessionService
                .GetWorkspaceAsync(workspaceId, tokens.Linked)
                .ConfigureAwait(false);
            ctx.Session = await _sessionService
                .GetSessionAsync(workspaceId, sessionId, tokens.Linked)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublishTurnEvent(
                sessionId,
                "TurnCancelled",
                new
                {
                    reason = "cancelled-during-load",
                    userMessagePersisted = false,
                    timelineFinalized = false,
                }
            );
            return End(AgentTurnResult.Cancelled(0, 0));
        }
        if (ctx.Workspace == null)
            return End(AgentTurnResult.Failed("WORKSPACE_NOT_FOUND", $"工作区不存在：'{workspaceId}'"));
        if (ctx.Session == null)
            return End(AgentTurnResult.Failed("SESSION_NOT_FOUND", $"会话不存在：'{sessionId}'"));

        try
        {
            await _sessionService
                .HealSessionHistoryAsync(workspaceId, sessionId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch { }

        var userMessage = UnifiedChatMessage.User(userText.Trim());
        try
        {
            var pendingImgs = HaloAgent.Infrastructure.Storage.SessionImageStash.Take(sessionId);
            if (pendingImgs != null && pendingImgs.Count > 0)
            {
                // S6 §4.1-2：按占位符在 userText 中的出现顺序排序（imageId 不在文本中的图沉底，保兼容）。
                // 与 adapter 交错（ChatCompletionsAdapter/ResponsesApiAdapter）共用同一纯函数，
                // 落盘顺序 == 发包顺序 == 转录顺序。
                userMessage.Images = ImagePlaceholder.OrderImagesByPlaceholder(
                    userMessage.Content,
                    pendingImgs
                );
            }
        }
        catch (Exception exImgs)
        {
            HaloLogger.App.Warn("[Image] 附件暂存取出失败，已降级为纯文本发送", exImgs);
        }
        // 卡锁定钩子：仅 roleplay 会话获取 per-session 写锁，从首条判定前持有到锁卡写回后释放，
        // 与首条消息落盘共用同一把写锁（消息在会话库、锁卡在独立库，物理不同库，不伪造跨库事务）。
        // coding 会话零触达本钩子，追加路径逐字不变。
        bool shouldLockCard =
            ctx.SpaceKind == SpaceKind.Roleplay
            && !string.IsNullOrWhiteSpace(ctx.SpaceInstanceId)
            && _roleplayStorageRoot != null;
        IDisposable? cardLockLease = null;
        try
        {
            if (shouldLockCard)
            {
                cardLockLease = await RoleplayCardLock
                    .AcquireSessionLeaseAsync(ctx.SpaceInstanceId!, sessionId, tokens.Linked)
                    .ConfigureAwait(false);
            }
            await _sessionService
                .AppendSessionMessageAsync(workspaceId, sessionId, userMessage, tokens.Linked)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cardLockLease?.Dispose();
            PublishTurnEvent(
                sessionId,
                "TurnCancelled",
                new
                {
                    reason = "cancelled-during-append",
                    userMessagePersisted = false,
                    timelineFinalized = false,
                }
            );
            return End(AgentTurnResult.Cancelled(0, 0));
        }
        ctx.UserMessage = userMessage;
        if (cardLockLease != null)
        {
            try
            {
                // 首条 user 消息发送成功：仅未锁时原子置 card_locked=1。已锁（并发双发第二条或
                // 后续消息）返回 ROLEPLAY_CARD_LOCKED，属正常语义，不阻断回合继续。
                CardLockResult cardLockResult = await RoleplayCardLock
                    .lockCardOnFirstMessage(
                        _roleplayStorageRoot!,
                        ctx.SpaceInstanceId!,
                        sessionId,
                        ctx.TurnRequestId,
                        null,
                        tokens.Linked
                    )
                    .ConfigureAwait(false);
                if (
                    !cardLockResult.Success
                    && !string.Equals(
                        cardLockResult.ErrorCode,
                        HaloErrorCodes.RoleplayCardLocked,
                        StringComparison.Ordinal
                    )
                )
                {
                    // 已锁是后续消息/并发双发的正常语义，不刷警告；其他错误才记录。
                    HaloLogger.App.Warn(
                        $"[Roleplay] 首条消息锁卡跳过：{cardLockResult.ErrorCode} {cardLockResult.ErrorMessage}"
                    );
                }
            }
            catch (OperationCanceledException)
            {
                // 取消优先：不落锁，保持 card_locked=0 可重试；已落消息由回合取消路径处理。
                cardLockLease.Dispose();
                cardLockLease = null;
                PublishTurnEvent(
                    sessionId,
                    "TurnCancelled",
                    new
                    {
                        reason = "cancelled-during-card-lock",
                        userMessagePersisted = true,
                        timelineFinalized = false,
                    }
                );
                return End(AgentTurnResult.Cancelled(0, 0));
            }
            catch (Exception exLock)
            {
                // 锁卡异常不影响已落盘消息与回合继续；fail-closed 体现为卡未被错误锁定。
                HaloLogger.App.Warn("[Roleplay] 首条消息锁卡钩子异常", exLock);
            }
            finally
            {
                cardLockLease?.Dispose();
            }
        }

        var (provider, model) = ResolveProviderAndModel(providerId, modelId, ctx.Session);
        ctx.Provider = provider;
        ctx.Model = model;
        ctx.SnapVision = model.SupportsVision;
        ctx.SnapMaxImages = VisionDefaults.ResolveMaxImages(model.MaxImagesPerTurn);
        try
        {
            if (_storageManager != null && ctx.SpaceKind != SpaceKind.Roleplay)
            {
                var skillMemory = new SkillMemoryService(_storageManager);
                var merged = skillMemory.GetMergedForPrompt(ctx.Workspace.RootPath);
                var skillEntries = merged
                    .GlobalSkills.Concat(merged.ProjectSkills)
                    .Where(e => e != null && e.Enabled)
                    .Select(e => new SystemPromptBuilder.StableSkillEntry(
                        e.Scope,
                        e.Name,
                        e.Summary,
                        e.Priority
                    ));
                ctx.SkillIndexBlock = SystemPromptBuilder.BuildSkillIndexBlock(skillEntries);
                if (
                    merged
                        .GlobalSkills.Concat(merged.ProjectSkills)
                        .Any(e =>
                            e != null
                            && e.Enabled
                            && string.Equals(e.Pin, "full", StringComparison.OrdinalIgnoreCase)
                        )
                )
                    HaloLogger.App.Warn(
                        "[Skill] 存在 pin=full 的 Skill，本期仅渲染索引行（正文按需经 skill_tool 拉取）"
                    );
                var memEntries = merged
                    .GlobalMemory.Concat(merged.ProjectMemory)
                    .Where(e =>
                        e != null
                        && e.Enabled
                        && !string.Equals(e.Pin, "archived", StringComparison.OrdinalIgnoreCase)
                    )
                    .Select(e => new SystemPromptBuilder.StableMemoryEntry(
                        e.Scope,
                        e.Name,
                        e.BodyMarkdown,
                        e.Priority
                    ));
                ctx.MemoryPinnedBlock = SystemPromptBuilder.BuildMemoryPinnedBlock(memEntries);
                if (!string.IsNullOrEmpty(ctx.SkillIndexBlock))
                    ctx.ResidentStableTokens += TokenBudgetService.EstimateTokens(
                        ctx.SkillIndexBlock
                    );
                if (!string.IsNullOrEmpty(ctx.MemoryPinnedBlock))
                    ctx.ResidentStableTokens += TokenBudgetService.EstimateTokens(
                        ctx.MemoryPinnedBlock
                    );
            }
        }
        catch (Exception exSnap)
        {
            HaloLogger.App.Warn("[Skill] Skill/Memory 快照失败，已回退空域继续会话", exSnap);
            ctx.SkillIndexBlock = null;
            ctx.MemoryPinnedBlock = null;
            ctx.ResidentStableTokens = 0;
        }

        if (string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase)) { }
        else if (_agentConfigService != null)
        {
            try
            {
                SubPolicy = new SubPolicySnapshot(_agentConfigService.GetInternal());
            }
            catch { }
        }
        try
        {
            if (
                !string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase)
                && ctx.SpaceKind != SpaceKind.Roleplay
            )
                _toolRegistry.Register(new SpawnSubAgentTool(SubPolicy.SubAgentEnabled));
        }
        catch { }
        ctx.SubPolicyBlock = SystemPromptBuilder.BuildSubAgentPolicyBlock(
            SubPolicy.SubAgentEnabled,
            SubPolicy.SubMaxParallel,
            SubPolicy.SubMaxIterations,
            SubPolicy.SubAllowExecCommand,
            SubPolicy.SubAllowFileWrite,
            SubPolicy.SubAllowSkillWrite,
            SubPolicy.SubAllowMemoryWrite
        );
        try
        {
            // 装配点由宿主注入 IGoalService（HostGoalServiceAdapter），与原 _storageManager 门控在当前装配下同进退。
            if (_goalService != null && ctx.SpaceKind != SpaceKind.Roleplay)
            {
                string mainId = sessionId;
                try
                {
                    if (
                        ctx.Session != null
                        && !string.IsNullOrWhiteSpace(ctx.Session.ParentSessionId)
                    )
                        mainId = ctx.Session.ParentSessionId!;
                }
                catch { }
                var (g, _) = _goalService.TryLoadGoal(workspaceId, mainId);
                ctx.GoalBlock = SystemPromptBuilder.BuildGoalBlock(g);
                if (
                    string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(ctx.GoalBlock)
                )
                    ctx.GoalBlock += "\n（你是子代理：仅可 goal_tool/get 查看，不可写入。）";
            }
        }
        catch
        {
            ctx.GoalBlock = null;
        }

        try
        {
            var promptCfg =
                _promptConfigService?.GetPromptConfigInternal() ?? PromptDefaults.CreateDefault();
            var preview = SystemPromptBuilder.BuildPreview(
                promptCfg,
                ctx.Workspace,
                pyOverride: null,
                dateOverride: null,
                skillIndexBlock: ctx.SkillIndexBlock,
                memoryPinnedBlock: ctx.MemoryPinnedBlock,
                goalBlock: ctx.GoalBlock
            );
            ctx.SystemPrompt = preview.AssembledText;
            if (!string.IsNullOrWhiteSpace(ctx.SubPolicyBlock))
                ctx.SystemPrompt = string.IsNullOrWhiteSpace(ctx.SystemPrompt)
                    ? ctx.SubPolicyBlock + "\n"
                    : ctx.SystemPrompt + "\n" + ctx.SubPolicyBlock + "\n";
            if (string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase))
                ctx.SystemPrompt += "\n" + SystemPromptBuilder.SubAgentSuffixBlock + "\n";
        }
        catch (OperationCanceledException)
        {
            await FinalizeCancelledTurnAsync(ctx, sessionId, 0, "cancelled-during-prompt")
                .ConfigureAwait(false);
            return End(AgentTurnResult.Cancelled(0, 0));
        }
        catch (Exception ex)
        {
            try
            {
                ctx.SystemPrompt = await SystemPromptBuilder
                    .BuildAsync(ctx.Workspace)
                    .ConfigureAwait(false);
            }
            catch (Exception ex2)
            {
                return End(AgentTurnResult.Failed("SYSTEM_PROMPT_ERROR", ex2.Message));
            }
            HaloLogger.App.Warn("[Prompt] 配置渲染失败，已回退默认模板", ex);
        }

        ctx.DataRoot = _storageManager?.CurrentDataRoot ?? string.Empty;
        int effectiveMax = MaxIterations;
        ctx.CfgExecDefaultMs = AgentDefaults.DefaultTimeoutMs;
        ctx.CfgExecMaxMs = AgentDefaults.MaxTimeoutMs;
        try
        {
            if (_agentConfigService != null)
            {
                var cfg = _agentConfigService.GetInternal();
                ctx.CfgExecDefaultMs = cfg.ExecDefaultTimeoutMs;
                ctx.CfgExecMaxMs = cfg.ExecMaxTimeoutMs;
                ctx.CfgAllowedCommands = cfg.AllowedCommands;
                ctx.CfgToolsPreset = cfg.ToolsPreset;
                ctx.CfgToolsAllow = cfg.ToolsAllowlist;
                ctx.CfgToolsDeny = cfg.ToolsDenylist;
                ctx.CfgClosedWorld = cfg.StrictToolsMode != StrictToolsMode.Off;
                ctx.CfgEnableJsonRepair = cfg.EnableJsonRepair;
                // 子实例的轮次上限来自 spawn 参数（或子默认设置），已在构造值中 clamp；
                // 全局轮次上限只作用于主轮，避免覆盖子实例各自独立的预算。
                if (!string.Equals(AgentRole, "sub", StringComparison.OrdinalIgnoreCase))
                {
                    if (cfg.MaxIterations == 0)
                        effectiveMax = 0;
                    else if (cfg.MaxIterations > 0)
                        effectiveMax = Math.Min(
                            cfg.MaxIterations,
                            AgentDefaults.HardIterationsCeil
                        );
                    else
                    {
                        HaloLogger.App.Warn(
                            $"[Agent] agent.json 轮次非法（{cfg.MaxIterations}），已回退构造值 {MaxIterations}"
                        );
                        effectiveMax = MaxIterations;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn("[Agent] 智能体行为配置读取失败，已回退构造值", ex);
            effectiveMax = MaxIterations;
        }
        ctx.EffectiveMax = effectiveMax;
        ResolvedMaxIterations = effectiveMax;
        if (effectiveMax == 0)
            HaloLogger.App.Warn($"[Agent] infinite iterations for session {sessionId}，仅取消/模型停手可结束");
        if (ctx.SpaceKind == SpaceKind.Roleplay)
        {
            // roleplay：通用工具恒为空集；解析/构造异常一律 fail-closed 为空，绝不 _toolRegistry.ToolNames 全量回退。
            ctx.TurnActiveSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ctx.DomainTools = RoleplayDomainToolSet.Empty;
            try
            {
                if (
                    _roleplayDomainTools != null
                    && _roleplayStorageRoot != null
                    && !string.IsNullOrWhiteSpace(ctx.SpaceInstanceId)
                )
                {
                    var rpStorage = new RoleplayStorage(_roleplayStorageRoot, ctx.SpaceInstanceId!);
                    string turnId = string.IsNullOrWhiteSpace(ctx.TurnRequestId)
                        ? "turn-" + Guid.NewGuid().ToString("N")
                        : ctx.TurnRequestId;
                    var identity = new RoleplayToolIdentity(
                        ctx.SpaceInstanceId!,
                        sessionId,
                        turnId,
                        string.Empty
                    );
                    ctx.RoleplayIdentity = identity;
                    ctx.RoleplayStaging = new RoleplayTurnStaging(rpStorage, identity);
                    ctx.DomainTools = _roleplayDomainTools;

                    var domainDefs = ctx.DomainTools.GetDefinitions();
                    if (domainDefs.Count > 0)
                    {
                        var domainBlock = new StringBuilder("\n[领域工具]\n");
                        foreach (ToolDefinition d in domainDefs)
                        {
                            domainBlock
                                .Append("- ")
                                .Append(d.Name)
                                .Append("：")
                                .Append(d.PromptBrief)
                                .Append('\n');
                            foreach (string rule in d.PromptRules)
                                domainBlock.Append("  · ").Append(rule).Append('\n');
                        }
                        ctx.SystemPrompt += domainBlock.ToString();
                    }
                }
            }
            catch
            {
                ctx.DomainTools = RoleplayDomainToolSet.Empty;
                ctx.RoleplayStaging?.Dispose();
                ctx.RoleplayStaging = null;
                ctx.RoleplayIdentity = null;
            }
        }
        else
        {
            try
            {
                var toolsCfgDoc = new AgentConfigDocument
                {
                    ToolsPreset = ctx.CfgToolsPreset,
                    ToolsAllowlist = ctx.CfgToolsAllow,
                    ToolsDenylist = ctx.CfgToolsDeny
                };
                var resolved = ToolPreset.ResolveActiveSet(_toolRegistry.ToolNames, toolsCfgDoc);
                ctx.TurnActiveSet = new HashSet<string>(resolved, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                ctx.TurnActiveSet = new HashSet<string>(
                    _toolRegistry.ToolNames,
                    StringComparer.OrdinalIgnoreCase
                );
            }
        }
        return new TurnPrepared { Ctx = ctx };
    }

    private (ProviderConfigView Provider, ModelConfig Model) ResolveProviderAndModel(
        string? providerId,
        string? modelId,
        SessionMetadata session
    )
    {
        ProviderConfigView? provider = null;
        if (_providerConfigService != null)
        {
            try
            {
                string pid = !string.IsNullOrWhiteSpace(providerId)
                    ? providerId!
                    : (session.ProviderId ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(pid))
                {
                    provider = _providerConfigService.GetProviderById(pid);
                }
                if (provider == null)
                {
                    var doc = _providerConfigService.GetProvidersConfigInternal();
                    provider =
                        doc.Providers.FirstOrDefault(p => p.Enabled)
                        ?? doc.Providers.FirstOrDefault();
                }
            }
            catch
            {
                provider = null;
            }
        }

        provider ??= new ProviderConfigView
        {
            Id = string.IsNullOrWhiteSpace(providerId) ? "provider_default" : providerId!,
            Name = "DefaultProvider",
            BaseUrl = "https://api.openai.com/v1"
        };

        string mid = !string.IsNullOrWhiteSpace(modelId)
            ? modelId!
            : (session.ModelId ?? string.Empty);
        ModelConfig? model = null;
        if (!string.IsNullOrWhiteSpace(mid))
        {
            model = provider.Models.FirstOrDefault(m =>
                string.Equals(m.Id, mid, StringComparison.OrdinalIgnoreCase)
            );
        }
        model ??=
            provider.Models.FirstOrDefault(m => m.Enabled)
            ?? provider.Models.FirstOrDefault()
            ?? new ModelConfig
            {
                Id = "gpt-4o",
                Protocol = LlmProtocolType.Chat,
                MaxContextTokens = 128000,
                MaxOutputTokens = 4096
            };

        return (provider, model);
    }
}
