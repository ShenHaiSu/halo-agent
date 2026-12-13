using System;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Results;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.Tools;

namespace HaloAgent.Services;

/// <summary>
/// 子代理轮执行器的最小消费面（D5：接口定义在消费方工程 HaloAgent.Services）。
/// SubAgentCoordinator 只经此面驱动子轮并读取终止原因/轮次上限，
/// 宿主 Host.Desktop.Services.AgentOrchestrator 经 HostSubAgentOrchestrator 适配实现。
/// </summary>
public interface ISubAgentOrchestrator
{
    /// <summary>200 轮硬中断时由宿主编排器标记的终止原因（供子终止 reason 判定）。</summary>
    string? SubTerminateReason { get; }

    /// <summary>本轮解析出的有效轮次上限（0=无限）。</summary>
    int ResolvedMaxIterations { get; }

    Task<AgentTurnResult> RunAgentTurnAsync(
        string workspaceId,
        string sessionId,
        string userText,
        string? providerId = null,
        string? modelId = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// 子代理轮执行器工厂（消费端接口）。宿主适配器按 Host.Desktop 的具体配置类型构造
/// AgentOrchestrator 并把接口参数映射回宿主类型；agentRole 固定为 "sub"。
/// </summary>
public interface ISubAgentOrchestratorFactory
{
    ISubAgentOrchestrator Create(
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
    );
}

/// <summary>
/// 默认工厂钩子。默认抛错；宿主程序集通过模块初始化器切换为真实桥实现
/// （与 AgentEventSinkDefaults 同源模式），存量 Stage 测试零改动即绿。
/// </summary>
public static class SubAgentOrchestratorFactoryDefaults
{
    public static Func<ISubAgentOrchestratorFactory> Factory { get; set; } =
        () =>
            throw new InvalidOperationException(
                "ISubAgentOrchestratorFactory 未初始化：宿主程序集应通过模块初始化器注入实现。"
            );
}
