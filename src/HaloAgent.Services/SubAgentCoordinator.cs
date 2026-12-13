using System.Collections.Concurrent;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Core.Results;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.Tools;

namespace HaloAgent.Services;

/// <summary>
/// need13-04：SubAgentCoordinator（只管建会话 + 起 Task + 等 + 取消 + 事件，不管 LLM 文本）。
/// </summary>
public sealed partial class SubAgentCoordinator
{
    private readonly ConcurrentDictionary<string, List<SubHandle>> _trees =
        new(StringComparer.Ordinal);
    private readonly IWorkspaceSessionService _sessions;
    private readonly ITokenBudgetService _budget;
    private readonly ILlmGatewayClient _gateway;
    private readonly IStoragePathProvider? _storageManager;
    private readonly IProviderConfigService? _providers;
    private readonly IPromptConfigService? _prompts;
    private readonly IAgentConfigService? _agentConfig;
    private readonly UsageMetricsService? _usage;
    private readonly IMcpClientBridge? _mcpManager;

    public SubAgentCoordinator(
        IWorkspaceSessionService sessions,
        ITokenBudgetService budget,
        ILlmGatewayClient gateway,
        IStoragePathProvider? storageManager = null,
        IProviderConfigService? providers = null,
        IPromptConfigService? prompts = null,
        IAgentConfigService? agentConfig = null,
        UsageMetricsService? usage = null,
        IMcpClientBridge? mcpManager = null
    )
    {
        _sessions = sessions;
        _budget = budget;
        _gateway = gateway;
        _storageManager = storageManager;
        _providers = providers;
        _prompts = prompts;
        _agentConfig = agentConfig;
        _usage = usage;
        _mcpManager = mcpManager;
    }

    /// <summary>need13：解析 spawn 参数（空→VALIDATION 拒；超 8000 截断+warning；model 非法回退+warning）。</summary>
    public static (SpawnCallSpec? Spec, string? ValidationFail, string? Warning) ParseSpawnCall(
        string callId,
        string argumentsJson
    )
    {
        string task = string.Empty,
            label = string.Empty,
            model = string.Empty,
            providerId = string.Empty;
        int? maxIter = null;
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson
            );
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, "[SUBAGENT_VALIDATION] spawn 参数非法：task 为空。", null);
            if (root.TryGetProperty("task", out var t) && t.ValueKind == JsonValueKind.String)
                task = t.GetString() ?? string.Empty;
            if (root.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String)
                label = l.GetString() ?? string.Empty;
            if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                model = m.GetString() ?? string.Empty;
            if (root.TryGetProperty("providerId", out var p) && p.ValueKind == JsonValueKind.String)
                providerId = p.GetString() ?? string.Empty;
            if (
                root.TryGetProperty("maxIterations", out var mi)
                && mi.ValueKind == JsonValueKind.Number
                && mi.TryGetInt32(out int v)
            )
                maxIter = v;
        }
        catch
        {
            return (null, "[SUBAGENT_VALIDATION] spawn 参数非法：task 为空。", null);
        }
        if (string.IsNullOrWhiteSpace(task))
            return (null, "[SUBAGENT_VALIDATION] spawn 参数非法：task 为空。", null);
        string warning = string.Empty;
        string t2 = task.Trim();
        if (t2.Length > 8000)
        {
            t2 = t2[..8000];
            warning = "[SUBAGENT_VALIDATION] spawn 参数 task 超 8000 字已截断。";
        }
        string lb = label.Trim();
        if (lb.Length > 20)
            lb = lb[..20];
        if (string.IsNullOrEmpty(lb))
            lb = t2.Length > 12 ? t2[..12] : t2;
        // 解析层只保下限；上限由建子阶段按本轮设置值封顶（见 CreateSubsAsync）。
        int? miClamped = maxIter.HasValue ? Math.Max(1, maxIter.Value) : null;
        return (
            new SpawnCallSpec
            {
                CallId = callId,
                Task = t2,
                Label = lb,
                Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
                ProviderId = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim(),
                MaxIterations = miClamped,
            },
            null,
            string.IsNullOrEmpty(warning) ? null : warning
        );
    }

    /// <summary>
    /// 建子：take 前 N 个（N=policy.SubMaxParallel），余下记 quotaRejected（不建会话，直接 Fail 回包）。
    /// mainProviderId/mainModelId 是调用方传入的本轮有效模型，作为子会话默认继承值；
    /// 不保证等于会话元数据中的历史模型。
    /// </summary>
    public async Task<(
        List<SubHandle> Handles,
        List<(string CallId, string FailText)> Rejected
    )> CreateSubsAsync(
        string workspaceId,
        string mainSessionId,
        IReadOnlyList<SpawnCallSpec> spawnCalls,
        string mainProviderId,
        string mainModelId,
        SubPolicySnapshot policy,
        // 用户取消令牌：子 CTS 只 linked 用户取消，主轮超时不级联到子。
        CancellationToken mainCt
    )
    {
        var handles = new List<SubHandle>();
        var rejected = new List<(string, string)>();
        int take = Math.Max(1, Math.Min(policy.SubMaxParallel, spawnCalls.Count));
        try
        {
            for (int i = 0; i < spawnCalls.Count; i++)
            {
                var spec = spawnCalls[i];
                if (i >= take)
                {
                    string quotaMsg =
                        $"[SUBAGENT_QUOTA_EXCEEDED] 本轮子代理并发超限（max={policy.SubMaxParallel}，本轮第{i + 1}个）。本次 spawn 已拒绝。请不要重试，先处理已启动的子结果，不足部分拆到下一轮或串行直做。";
                    rejected.Add((spec.CallId, quotaMsg));
                    // need23：落拒绝记录（设置中心·子运行监控卡可见）
                    RecordRejection("SUBAGENT_QUOTA_EXCEEDED", spec.CallId, quotaMsg);
                    continue;
                }
                // model 覆盖：存在且 Enabled 否则回退主模型 + warning
                string providerId = mainProviderId,
                    modelId = mainModelId;
                string? modelWarning = null;
                if (!string.IsNullOrWhiteSpace(spec.Model) && _providers != null)
                {
                    try
                    {
                        var doc = _providers.GetProvidersConfigInternal();
                        var found = doc
                            .Providers.SelectMany(p => p.Models.Select(m => (P: p, M: m)))
                            .FirstOrDefault(x =>
                                string.Equals(
                                    x.M.Id,
                                    spec.Model,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            );
                        if (found.M != null && found.P.Enabled && found.M.Enabled)
                        {
                            providerId = found.P.Id;
                            modelId = found.M.Id;
                        }
                        else
                        {
                            modelWarning =
                                $"[SUBAGENT_VALIDATION] spawn 参数模型 {spec.Model} 不存在已回退主模型。";
                        }
                    }
                    catch
                    {
                        modelWarning = $"[SUBAGENT_VALIDATION] spawn 参数模型 {spec.Model} 不存在已回退主模型。";
                    }
                }
                if (!string.IsNullOrWhiteSpace(spec.ProviderId))
                    providerId = spec.ProviderId!;
                // 设置值为硬顶：模型单次自报只能向下调，超出按设置值执行。
                int settingCap = Math.Max(1, policy.SubMaxIterations);
                int subMaxIter = spec.MaxIterations.HasValue
                    ? Math.Min(settingCap, Math.Max(1, spec.MaxIterations.Value))
                    : settingCap;
                if (spec.MaxIterations.HasValue && spec.MaxIterations.Value > settingCap)
                {
                    HaloLogger.App.Warn(
                        $"[SubAgent] spawn 自报轮次 {spec.MaxIterations.Value} 超出设置上限 {settingCap}，已按上限执行（callId={spec.CallId}）"
                    );
                }

                var meta = await _sessions
                    .CreateSubSessionAsync(
                        workspaceId,
                        title: null,
                        providerId,
                        modelId,
                        parentSessionId: mainSessionId,
                        agentRole: "sub",
                        subLabel: spec.Label,
                        createdByCallId: spec.CallId,
                        taskPrompt: spec.Task
                    )
                    .ConfigureAwait(false);
                Publish(
                    mainSessionId,
                    "SubAgentsStarted",
                    new
                    {
                        subs = new[]
                        {
                            new
                            {
                                callId = spec.CallId,
                                subId = meta.Id,
                                label = spec.Label
                            }
                        },
                        total = spawnCalls.Count,
                        maxParallel = policy.SubMaxParallel,
                    }
                );
                var subCts = CancellationTokenSource.CreateLinkedTokenSource(mainCt);
                string taskText = spec.Task;
                string subId = meta.Id;
                string lbl = spec.Label;
                var handle = new SubHandle
                {
                    SubSessionId = subId,
                    CallId = spec.CallId,
                    Label = lbl,
                    Cts = subCts,
                    StartedAtUtc = DateTime.UtcNow,
                    Task = Task.Run(
                        () =>
                            RunSubTurnAsync(
                                workspaceId,
                                subId,
                                mainSessionId,
                                taskText,
                                providerId,
                                modelId,
                                subMaxIter,
                                policy,
                                modelWarning,
                                subCts.Token
                            ),
                        subCts.Token
                    ),
                };
                var list = _trees.GetOrAdd(mainSessionId, _ => new List<SubHandle>());
                lock (list)
                {
                    list.Add(handle);
                }
                handles.Add(handle);
            }
        }
        catch
        {
            // need22-P1 T2：建子中途失败，已建子取消+摘除+Dispose，不泄漏 CTS，再原样抛出。
            CleanupCreatedHandles(mainSessionId, handles);
            throw;
        }
        return (handles, rejected);
    }

    /// <summary>need22-P1 T2：建子失败清理（已建 handles 取消+摘除+Dispose，不泄漏 CTS）。</summary>
    private void CleanupCreatedHandles(string mainSessionId, List<SubHandle> handles)
    {
        try
        {
            if (_trees.TryGetValue(mainSessionId, out var list))
            {
                lock (list)
                {
                    foreach (var h in handles)
                        list.Remove(h);
                }
            }
        }
        catch { }
        foreach (var h in handles)
        {
            try
            {
                h.Cts.Cancel();
            }
            catch { }
            try
            {
                h.Cts.Dispose();
            }
            catch { }
        }
    }

    private async Task<AgentTurnResult> RunSubTurnAsync(
        string workspaceId,
        string subSessionId,
        string parentSessionId,
        string task,
        string providerId,
        string modelId,
        int subMaxIter,
        SubPolicySnapshot policy,
        string? modelWarning,
        CancellationToken subCt
    )
    {
        ISubAgentOrchestrator? subOrch = null;
        try
        {
            await SetSubStatusAsync(workspaceId, subSessionId, "running").ConfigureAwait(false);
            Publish(
                parentSessionId,
                "SubAgentProgress",
                new
                {
                    subId = subSessionId,
                    status = "running",
                    reason = (string?)null,
                    iteration = 0,
                    toolCount = 0
                }
            );
            var subReg = ToolRoleRegistries.ForSubRole(policy);
            // 子代理用独立 registry，默认不含 MCP 工具；注入 mcp_discover + 已连接 server 的工具。
            _mcpManager?.RegisterToolsInto(subReg);
            // D5：不直引宿主 AgentOrchestrator；经消费端工厂接口由宿主实现注入（module initializer）。
            subOrch = SubAgentOrchestratorFactoryDefaults
                .Factory()
                .Create(
                    _sessions,
                    _budget,
                    _gateway,
                    subReg,
                    _storageManager,
                    _providers,
                    _prompts,
                    maxIterations: subMaxIter,
                    agentConfig: _agentConfig,
                    usage: _usage,
                    policy: policy
                );
            var r = await subOrch
                .RunAgentTurnAsync(workspaceId, subSessionId, task, providerId, modelId, subCt)
                .ConfigureAwait(false);
            string subStatus = MapSubStatus(r);
            string subReason = MapSubReason(r, subOrch);
            await SetSubStatusAsync(workspaceId, subSessionId, subStatus).ConfigureAwait(false);
            Publish(
                parentSessionId,
                "SubAgentProgress",
                new
                {
                    subId = subSessionId,
                    status = subStatus,
                    reason = subReason,
                    iteration = r.Iterations,
                    toolCount = r.ToolExecutions
                }
            );
            return r;
        }
        catch (OperationCanceledException)
        {
            string cancelReason = subOrch?.SubTerminateReason ?? "user_cancel";
            int canceledIteration = subOrch?.ResolvedMaxIterations ?? 0;
            try
            {
                await SetSubStatusAsync(workspaceId, subSessionId, "cancelled")
                    .ConfigureAwait(false);
            }
            catch { }
            Publish(
                parentSessionId,
                "SubAgentProgress",
                new
                {
                    subId = subSessionId,
                    status = "cancelled",
                    reason = cancelReason,
                    iteration = canceledIteration,
                    toolCount = 0
                }
            );
            return AgentTurnResult.Cancelled(canceledIteration, 0);
        }
        catch (Exception ex)
        {
            try
            {
                await SetSubStatusAsync(workspaceId, subSessionId, "failed").ConfigureAwait(false);
            }
            catch { }
            return AgentTurnResult.Failed("SUB_EXEC_ERROR", ex.Message);
        }
    }

    /// <summary>
    /// 子轮结果到会话终态的单一映射；截断单列，避免与 Barrier 的失败判定口径漂移。
    /// </summary>
    private static string MapSubStatus(AgentTurnResult result) =>
        result.WasCancelled
            ? "cancelled"
            : result.WasTruncated
                ? "truncated"
                : result.Success
                    ? "succeeded"
                    : "failed";

    /// <summary>推断子代理终止原因：truncated→soft_stop；Cancelled→优先读取 orchestrator 标记的 hard_stop，否则 user_cancel。</summary>
    private static string MapSubReason(AgentTurnResult result, ISubAgentOrchestrator? orch)
    {
        if (result.WasTruncated)
            return "soft_stop_200_iterations";
        if (result.WasCancelled)
            return string.IsNullOrWhiteSpace(orch?.SubTerminateReason)
                ? "user_cancel"
                : orch.SubTerminateReason;
        return null!;
    }
}
