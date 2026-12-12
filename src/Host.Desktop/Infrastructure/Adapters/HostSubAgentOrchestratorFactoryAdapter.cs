using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Results;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Infrastructure.Adapters;

/// <summary>
/// 宿主程序集模块初始化器：把子代理轮执行器工厂注入消费方静态钩子。
/// 与 AgentEventSinkBootstrap（CefAgentEventSink.cs）同源模式，
/// 使存量 Stage 测试（引用 Host.Desktop）零改动即绿。
/// </summary>
internal static class SubAgentOrchestratorBootstrap
{
    [ModuleInitializer]
    internal static void Register() =>
        HaloAgent.Services.SubAgentOrchestratorFactoryDefaults.Factory = () =>
            new HostSubAgentOrchestratorFactory();
}

/// <summary>
/// ISubAgentOrchestratorFactory 宿主适配器：由消费方传入的接口参数映射回宿主
/// AgentOrchestrator 的具体配置类型（宿主类型不出 Host，D5）。
/// </summary>
public sealed class HostSubAgentOrchestratorFactory : ISubAgentOrchestratorFactory
{
    public ISubAgentOrchestrator Create(
        IWorkspaceSessionService sessions,
        ITokenBudgetService budget,
        ILlmGatewayClient gateway,
        ToolRegistry toolRegistry,
        IStoragePathProvider? storage,
        IProviderConfigService? providers,
        IPromptConfigService? prompts,
        int maxIterations,
        IAgentConfigService? agentConfig,
        UsageMetricsService? usage,
        SubPolicySnapshot policy
    ) =>
        new HostSubAgentOrchestrator(
            new AgentOrchestrator(
                sessions,
                budget,
                gateway,
                toolRegistry,
                storage as StoragePathManager,
                providers,
                prompts as PromptConfigService,
                maxIterations: maxIterations,
                agentConfigService: agentConfig as AgentConfigService,
                usageMetrics: usage,
                subPolicy: policy,
                agentRole: "sub",
                goalService: storage == null
                    ? null
                    : new Host.Desktop.Tools.Adapters.HostGoalServiceAdapter(
                        new Host.Desktop.Services.GoalService(storage.CurrentDataRoot)
                    )
            )
        );
}

/// <summary>ISubAgentOrchestrator 宿主适配器：转发到宿主 AgentOrchestrator。</summary>
public sealed class HostSubAgentOrchestrator : ISubAgentOrchestrator
{
    private readonly AgentOrchestrator _inner;

    public HostSubAgentOrchestrator(AgentOrchestrator inner) => _inner = inner;

    public string? SubTerminateReason => _inner.SubTerminateReason;

    public int ResolvedMaxIterations => _inner.ResolvedMaxIterations;

    public Task<AgentTurnResult> RunAgentTurnAsync(
        string workspaceId,
        string sessionId,
        string userText,
        string? providerId = null,
        string? modelId = null,
        CancellationToken cancellationToken = default
    ) =>
        _inner.RunAgentTurnAsync(
            workspaceId,
            sessionId,
            userText,
            providerId,
            modelId,
            cancellationToken
        );
}
