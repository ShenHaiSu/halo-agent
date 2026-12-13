using HaloAgent.Bridge.Contracts;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.ModelCatalog;
using Host.Desktop.Plugins;

namespace Host.Desktop.Bridge;

/// <summary>前端 window.hostBridge 门面（need21-B02 薄路由；82 方法已切入 Bridges/*）。</summary>
public sealed partial class HostBridgeFacade : IHostBridgeFacade
{
    private Form? _mainForm;
    private readonly StoragePathManager _storageManager;
    private readonly HaloHttpClientFactory _httpClientFactory;
    private readonly ProviderConfigService _providerConfigService;
    private ModelCatalogIgnoreStore? _modelCatalogIgnoreStore;
    private ProviderModelCatalogService? _modelCatalogService;
    private readonly PromptConfigService _promptConfigService;
    private readonly AgentConfigService _agentConfigService;
    private readonly ILlmGatewayClient _llmGatewayClient;
    private readonly ISessionRepository _sessionRepository;
    private readonly IWorkspaceSessionService _workspaceSessionService;
    private readonly ITokenBudgetService _tokenBudgetService;
    private readonly SessionOperationCoordinator _sessionOperations;
    private ToolRegistry? _toolRegistry;
    private IAgentOrchestrator? _agentOrchestrator;
    private ICompactionService? _compactionService;
    private WorkspaceStorageMaintenanceService? _storageMaintenance;
    private SubAgentCoordinator? _subCoordinator;
    private readonly bool _gpuDisabled;

    internal HaloHttpClientFactory HttpClientFactoryInternal => _httpClientFactory;

    private IAgentOrchestrator AgentOrchestrator =>
        _agentOrchestrator ??= new AgentOrchestrator(
            _workspaceSessionService,
            _tokenBudgetService,
            _llmGatewayClient,
            ToolRegistryInternal,
            _storageManager,
            new Host.Desktop.Infrastructure.Adapters.HostProviderConfigServiceAdapter(
                _providerConfigService
            ),
            _promptConfigService,
            agentConfigService: _agentConfigService,
            usageMetrics: UsageMetricsServiceInternal,
            coordinator: _subCoordinator,
            goalService: new Host.Desktop.Tools.Adapters.HostGoalServiceAdapter(
                new Host.Desktop.Services.GoalService(_storageManager.CurrentDataRoot)
            )
        );

    private ICompactionService CompactionService =>
        _compactionService ??= new CompactionService(
            _workspaceSessionService,
            _tokenBudgetService,
            _llmGatewayClient,
            new Host.Desktop.Infrastructure.Adapters.HostProviderConfigServiceAdapter(
                _providerConfigService
            ),
            UsageMetricsServiceInternal
        );

    private ToolRegistry ToolRegistryInternal => _toolRegistry ??= new ToolRegistry();

    private WorkspaceStorageMaintenanceService StorageMaintenance =>
        _storageMaintenance ??= new WorkspaceStorageMaintenanceService(
            _storageManager,
            _sessionRepository,
            _sessionOperations,
            WorkspaceLifecycleGate.Shared
        );

    public HostBridgeFacade(
        Form? mainForm,
        StoragePathManager storageManager,
        bool gpuDisabled = false,
        HaloHttpClientFactory? httpClientFactory = null,
        ProviderConfigService? providerConfigService = null,
        ILlmGatewayClient? llmGatewayClient = null,
        ISessionRepository? sessionRepository = null,
        IWorkspaceSessionService? workspaceSessionService = null,
        ITokenBudgetService? tokenBudgetService = null,
        IAgentOrchestrator? agentOrchestrator = null,
        ICompactionService? compactionService = null,
        PromptConfigService? promptConfigService = null,
        AgentConfigService? agentConfigService = null,
        SkillMemoryService? skillMemoryService = null,
        SubAgentCoordinator? subCoordinator = null,
        ToolRegistry? toolRegistry = null,
        SessionOperationCoordinator? sessionOperationCoordinator = null,
        ModelCatalogIgnoreStore? modelCatalogIgnoreStore = null,
        ProviderModelCatalogService? modelCatalogService = null,
        PluginLoader? pluginLoader = null,
        Host.Desktop.Mcp.McpClientManager? mcpManager = null
    )
    {
        _mainForm = mainForm ?? Application.OpenForms.Cast<Form>().FirstOrDefault();
        _storageManager = storageManager ?? throw new ArgumentNullException(nameof(storageManager));
        _gpuDisabled = gpuDisabled;
        _httpClientFactory = httpClientFactory ?? new HaloHttpClientFactory();
        _providerConfigService = providerConfigService!;
        _modelCatalogIgnoreStore = modelCatalogIgnoreStore;
        _modelCatalogService = modelCatalogService;
        _promptConfigService = promptConfigService ?? new PromptConfigService(_storageManager);
        _agentConfigService = agentConfigService ?? new AgentConfigService(_storageManager);
        _llmGatewayClient =
            llmGatewayClient
            ?? new LlmGatewayClient(
                new Host.Desktop.LlmGateway.Adapters.HostLogDirectoryAdapter(_storageManager),
                new PrefixCachePredictorAdapter(),
                new PromptLastSentStoreAdapter(),
                new TokenBudgetService(),
                _httpClientFactory
            );
        _sessionRepository = sessionRepository ?? new SessionRepository(_storageManager);
        _sessionOperations = sessionOperationCoordinator ?? SessionOperationCoordinator.Shared;
        _workspaceSessionService =
            workspaceSessionService
            ?? new WorkspaceSessionService(
                _sessionRepository,
                _sessionOperations,
                WorkspaceLifecycleGate.Shared,
                id => _subCoordinator?.CancelTree(id)
            );
        _tokenBudgetService =
            tokenBudgetService
            ?? new TokenBudgetService(
                providerConfigService is null
                    ? null
                    : new Host.Desktop.Infrastructure.Adapters.HostProviderConfigServiceAdapter(
                        providerConfigService
                    ),
                _workspaceSessionService
            );
        _agentOrchestrator = agentOrchestrator;
        _compactionService = compactionService;
        _subCoordinator = subCoordinator;
        _toolRegistry = toolRegistry;
        _skillMemoryServiceOpt = skillMemoryService;
        _pluginLoader = pluginLoader;
        _mcpManager = mcpManager;
    }

    /// <summary>need21-B01: DI 路径回填宿主窗体。</summary>
    public void AttachForm(Form form)
    {
        _mainForm ??= form;
    }

    /// <summary>
    /// 挂起删除启动恢复与回合收尾续删入口：扫描全部工作区墓碑并经既有物理删链清树。幂等静默。
    /// </summary>
    public Task<int> DeletePendingSessionsAsync(CancellationToken ct = default) =>
        _workspaceSessionService.DeletePendingSessionsAsync(ct);

    /// <summary>
    public Task<T> InvokeOnUiThreadAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var form = _mainForm;

        if (form == null || form.IsDisposed)
        {
            tcs.SetCanceled();
            return tcs.Task;
        }

        if (form.InvokeRequired)
        {
            form.BeginInvoke(
                new Action(() =>
                {
                    try
                    {
                        tcs.SetResult(action());
                    }
                    catch (Exception ex)
                    {
                        tcs.SetException(ex);
                    }
                })
            );
        }
        else
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }

        return tcs.Task;
    }
}
