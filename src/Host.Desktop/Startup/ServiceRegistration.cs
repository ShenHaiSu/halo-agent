using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.Services;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;
using Host.Desktop.Bridge;
using Host.Desktop.Infrastructure.Adapters;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.LlmGateway;
using Host.Desktop.Plugins;
using Host.Desktop.Services;
using Host.Desktop.Tools.Adapters;

namespace Host.Desktop.Startup;

/// <summary>
/// need21-B01: CompositionRoot。Program.Main 只保留 TLS→守卫→Run，其余初始化逐段搬入此处。
/// 单方法 ≤60 行（B01 验收）。
/// </summary>
public static class ServiceRegistration
{
    public static HaloServiceProvider AddHaloAgent(
        StoragePathManager storage,
        Form? mainForm = null,
        bool gpuDisabled = false
    )
    {
        var p = new HaloServiceProvider();
        AddStorage(p, storage);
        AddConfig(p);
        AddGateway(p);
        AddSession(p);
        AddTools(p);
        AddMcp(p);
        AddPlugins(p, storage);
        AddAgent(p);
        AddBridge(p, mainForm, gpuDisabled);
        return p;
    }

    public static void AddStorage(HaloServiceProvider p, StoragePathManager storage)
    {
        p.AddSingleton(storage);
        // Stage 6 Step 0.2：存储路径根消费端接口 → 宿主 StoragePathManager（直接实现）。
        p.AddSingleton<IStoragePathProvider>(storage);
        p.AddSingleton<ISessionRepository>(sp => new SessionRepository(
            sp.GetRequiredService<StoragePathManager>()
        ));
        p.AddSingleton(sp => new SessionHistoryDb(sp.GetRequiredService<StoragePathManager>()));
        p.AddSingleton(sp => new SessionHistoryStore(sp.GetRequiredService<SessionHistoryDb>()));
    }

    public static void AddConfig(HaloServiceProvider p)
    {
        p.AddSingleton(sp => new HaloHttpClientFactory());
        p.AddSingleton(sp => new ProviderConfigService(
            sp.GetRequiredService<StoragePathManager>(),
            sp.GetRequiredService<HaloHttpClientFactory>()
        ));
        p.AddSingleton(sp => new ModelCatalogIgnoreStore(
            sp.GetRequiredService<StoragePathManager>()
        ));
        p.AddSingleton(sp => new ModelCatalog.ProviderModelCatalogService(
            sp.GetRequiredService<ProviderConfigService>(),
            sp.GetRequiredService<HaloHttpClientFactory>(),
            sp.GetRequiredService<ModelCatalogIgnoreStore>()
        ));
        p.AddSingleton(sp => new PromptConfigService(sp.GetRequiredService<StoragePathManager>()));
        p.AddSingleton(sp => new AgentConfigService(sp.GetRequiredService<StoragePathManager>()));
        p.AddSingleton(sp => new ProviderExportService(
            sp.GetRequiredService<ProviderConfigService>(),
            sp.GetRequiredService<UsageMetricsService>(),
            sp.GetRequiredService<StoragePathManager>()
        ));
        p.AddSingleton(sp => new ProviderImportService(
            sp.GetRequiredService<ProviderConfigService>(),
            sp.GetRequiredService<UsageMetricsService>()
        ));
        // Stage 6 Step 0.2：配置消费端接口 → 宿主适配器/直接实现（不改动现有业务注册）。
        p.AddSingleton<IProviderConfigService>(sp => new HostProviderConfigServiceAdapter(
            sp.GetRequiredService<ProviderConfigService>()
        ));
        p.AddSingleton<IPromptConfigService>(sp => sp.GetRequiredService<PromptConfigService>());
        p.AddSingleton<IAgentConfigService>(sp => sp.GetRequiredService<AgentConfigService>());
    }

    public static void AddGateway(HaloServiceProvider p)
    {
        p.AddSingleton<ILlmGatewayClient>(sp => new LlmGatewayClient(
            new Host.Desktop.LlmGateway.Adapters.HostLogDirectoryAdapter(
                sp.GetRequiredService<StoragePathManager>()
            ),
            new Host.Desktop.LlmGateway.Adapters.HostPrefixPredictorAdapter(),
            new Host.Desktop.LlmGateway.Adapters.HostPromptLastSentStoreAdapter(),
            new Host.Desktop.LlmGateway.Adapters.HostTokenBudgetAdapter(),
            sp.GetRequiredService<HaloHttpClientFactory>()
        ));
    }

    public static void AddSession(HaloServiceProvider p)
    {
        p.AddSingleton<IWorkspaceSessionService>(sp => new WorkspaceSessionService(
            sp.GetRequiredService<ISessionRepository>()
        ));
        p.AddSingleton<ITokenBudgetService>(sp => new TokenBudgetService(
            sp.GetRequiredService<IProviderConfigService>(),
            sp.GetRequiredService<IWorkspaceSessionService>()
        ));
    }

    public static void AddTools(HaloServiceProvider p)
    {
        // Stage 5.1：Tools 消费端接口的宿主适配器注入。
        // ToolRegistry 以 Activator.CreateInstance 无参构造反射创建 GoalTool/ViewImageTool，
        // 故用静态工厂/属性注入而非改构造函数，17 工具注册计数不受影响。
        GoalTool.DefaultServiceFactory = (ws, sess, dataRoot) =>
            new HostGoalServiceAdapter(new GoalService(dataRoot));
        ViewImageTool.Store = new HostImageAttachmentStoreAdapter();
        p.AddSingleton(sp => new ToolRegistry());
    }

    /// <summary>
    /// MCP 客户端注册（置于 AddTools 之后、AddPlugins 之前）：配置存储与生命周期管理器均为单例，
    /// 与插件系统共用同一个 ToolRegistry 实例。只加 AddSingleton，不新增程序集。
    /// </summary>
    public static void AddMcp(HaloServiceProvider p, StoragePathManager? storage = null)
    {
        p.AddSingleton<Host.Desktop.Mcp.IMcpServerConfigStore>(
            sp => new Host.Desktop.Mcp.McpServerConfigStore(
                (storage ?? sp.GetRequiredService<StoragePathManager>()).McpServersFilePath
            )
        );
        p.AddSingleton(sp => new Host.Desktop.Mcp.McpClientManager(
            sp.GetRequiredService<Host.Desktop.Mcp.IMcpServerConfigStore>(),
            sp.GetRequiredService<ToolRegistry>(),
            transportFactory: null,
            httpClientFactory: () => sp.GetRequiredService<HaloHttpClientFactory>().CreateClient(),
            auditRoot: (storage ?? sp.GetRequiredService<StoragePathManager>()).CurrentDataRoot
        ));
        // Stage 6 Step 0.3：MCP 消费端接口 → 宿主适配器（转发 McpClientManager）。
        p.AddSingleton<IMcpPromptSource>(sp => new HostMcpPromptSourceAdapter(
            sp.GetRequiredService<Host.Desktop.Mcp.McpClientManager>()
        ));
        p.AddSingleton<IMcpClientBridge>(sp => new HostMcpClientBridgeAdapter(
            sp.GetRequiredService<Host.Desktop.Mcp.McpClientManager>()
        ));
    }

    /// <summary>
    /// 插件系统注册（置于 AddTools 之后、AddBridge 之前）：Store / Registrar / 方法/UI 目录 / Loader 均为单例，
    /// Bridge 从容器取同一个 Loader 实例。只加 AddSingleton，不新增程序集。
    /// </summary>
    public static void AddPlugins(HaloServiceProvider p, StoragePathManager storage)
    {
        p.AddSingleton<IPluginStore>(sp => new PluginStore(storage.PluginRegistryFilePath));
        p.AddSingleton(sp => new PluginMethodRegistry());
        p.AddSingleton(sp => new PluginUiRegistry());
        p.AddSingleton<IPluginCapabilityRegistrar>(sp => new PluginCapabilityRegistrar(
            sp.GetRequiredService<ToolRegistry>()
        ));
        p.AddSingleton(sp => new PluginSandbox(new SandboxProcessFactory()));
        p.AddSingleton<IPluginExecutorFactory>(sp => new KindAwarePluginExecutorFactory(
            sp.GetRequiredService<PluginSandbox>()
        ));
        p.AddSingleton<IBridgeEventSink>(sp => new BridgeEventSink());
        p.AddSingleton(sp => new PluginLoader(
            sp.GetRequiredService<IPluginStore>(),
            new PluginFileSystem(),
            sp.GetRequiredService<IPluginCapabilityRegistrar>(),
            sp.GetRequiredService<PluginMethodRegistry>(),
            sp.GetRequiredService<PluginUiRegistry>(),
            sp.GetRequiredService<IPluginExecutorFactory>(),
            sp.GetRequiredService<IBridgeEventSink>(),
            storage.PluginsDirectory
        ));
    }

    public static void AddAgent(HaloServiceProvider p)
    {
        p.AddSingleton(sp => new UsageMetricsService(sp.GetRequiredService<StoragePathManager>()));
        p.AddSingleton(sp => new SkillMemoryService(sp.GetRequiredService<StoragePathManager>()));
        p.AddSingleton(sp => new SubAgentCoordinator(
            sp.GetRequiredService<IWorkspaceSessionService>(),
            sp.GetRequiredService<ITokenBudgetService>(),
            sp.GetRequiredService<ILlmGatewayClient>(),
            sp.GetRequiredService<StoragePathManager>(),
            sp.GetRequiredService<IProviderConfigService>(),
            sp.GetRequiredService<PromptConfigService>(),
            sp.GetRequiredService<AgentConfigService>(),
            sp.GetRequiredService<UsageMetricsService>(),
            sp.GetRequiredService<IMcpClientBridge>()
        ));
        p.AddSingleton<IAgentOrchestrator>(sp => new AgentOrchestrator(
            sp.GetRequiredService<IWorkspaceSessionService>(),
            sp.GetRequiredService<ITokenBudgetService>(),
            sp.GetRequiredService<ILlmGatewayClient>(),
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<StoragePathManager>(),
            sp.GetRequiredService<IProviderConfigService>(),
            sp.GetRequiredService<PromptConfigService>(),
            agentConfigService: sp.GetRequiredService<AgentConfigService>(),
            usageMetrics: sp.GetRequiredService<UsageMetricsService>(),
            coordinator: sp.GetRequiredService<SubAgentCoordinator>(),
            sink: new CefAgentEventSink(),
            goalService: new HostGoalServiceAdapter(
                new GoalService(sp.GetRequiredService<StoragePathManager>().CurrentDataRoot)
            )
        ));
        p.AddSingleton<ICompactionService>(sp => new CompactionService(
            sp.GetRequiredService<IWorkspaceSessionService>(),
            sp.GetRequiredService<ITokenBudgetService>(),
            sp.GetRequiredService<ILlmGatewayClient>(),
            sp.GetRequiredService<IProviderConfigService>(),
            sp.GetRequiredService<UsageMetricsService>()
        ));
    }

    public static void AddBridge(HaloServiceProvider p, Form? mainForm, bool gpuDisabled)
    {
        SkillWriter.ChangedNotifier = (isSkill, scope, name) =>
        {
            try
            {
                JsEventDispatcher.Publish(
                    "config:skill-memory-changed",
                    new
                    {
                        kind = isSkill ? "skill" : "memory",
                        scope,
                        name
                    }
                );
            }
            catch { }
        };
        p.AddSingleton(mainForm as object ?? new object());
        p.AddSingleton(sp => new HostBridgeFacade(
            mainForm,
            sp.GetRequiredService<StoragePathManager>(),
            gpuDisabled,
            httpClientFactory: sp.GetRequiredService<HaloHttpClientFactory>(),
            providerConfigService: sp.GetRequiredService<ProviderConfigService>(),
            llmGatewayClient: sp.GetRequiredService<ILlmGatewayClient>(),
            sessionRepository: sp.GetRequiredService<ISessionRepository>(),
            workspaceSessionService: sp.GetRequiredService<IWorkspaceSessionService>(),
            tokenBudgetService: sp.GetRequiredService<ITokenBudgetService>(),
            agentOrchestrator: sp.GetRequiredService<IAgentOrchestrator>(),
            compactionService: sp.GetRequiredService<ICompactionService>(),
            promptConfigService: sp.GetRequiredService<PromptConfigService>(),
            agentConfigService: sp.GetRequiredService<AgentConfigService>(),
            skillMemoryService: sp.GetRequiredService<SkillMemoryService>(),
            subCoordinator: sp.GetRequiredService<SubAgentCoordinator>(),
            toolRegistry: sp.GetRequiredService<ToolRegistry>(),
            pluginLoader: sp.GetRequiredService<PluginLoader>(),
            mcpManager: sp.GetRequiredService<Host.Desktop.Mcp.McpClientManager>()
        ));
    }
}
