#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;
using HaloAgent.LlmGateway.Models;
using HaloAgent.Services;
using HaloAgent.Services.Agent;
using HaloAgent.Tools;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Adapters;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 子代理生成时应继承主代理本轮实际解析并使用的模型，而不是会话元数据中的历史模型。
/// </summary>
public sealed class SubAgentModelInheritanceTests : IDisposable
{
    private const string PrimaryProviderId = "provider-primary";
    private const string AlternateProviderId = "provider-alternate";
    private const string ModelA = "model-a";
    private const string ModelB = "model-b";
    private const string ModelC = "model-c";
    private const string AlternateOnlyModel = "alternate-model";

    private readonly string _tempRoot;
    private readonly StoragePathManager _storage;
    private readonly SessionRepository _repository;
    private readonly WorkspaceSessionService _service;
    private readonly AgentConfigService _agentService;
    private readonly TokenBudgetService _budgetService;
    private readonly ProviderConfigService _providers;
    private readonly string _projectDir;
    private readonly WorkspaceInfo _workspace;

    public SubAgentModelInheritanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SubModelInherit_{Guid.NewGuid():N}");
        string bootstrapRoot = Path.Combine(_tempRoot, "Bootstrap");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _repository = new SessionRepository(_storage);
        _service = new WorkspaceSessionService(_repository);
        _agentService = new AgentConfigService(_storage);
        _budgetService = new TokenBudgetService();
        _providers = new ProviderConfigService(_storage, new HaloHttpClientFactory());
        _projectDir = Path.Combine(_tempRoot, "Projects", "SubModelInherit");
        Directory.CreateDirectory(_projectDir);
        _workspace = _service
            .AddOrUpdateWorkspaceAsync(_projectDir, "子代理模型继承测试")
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private void SeedProviders()
    {
        _providers.SaveProvidersConfig(
            new ProvidersConfigDocument
            {
                ActiveProviderId = PrimaryProviderId,
                ActiveModelId = ModelA,
                Providers = new List<ProviderConfig>
                {
                    new ProviderConfig
                    {
                        Id = PrimaryProviderId,
                        Name = "主测试服务商",
                        Enabled = true,
                        BaseUrl = "https://provider.invalid/v1",
                        Models = new List<ModelConfig>
                        {
                            new ModelConfig { Id = ModelA, Enabled = true },
                            new ModelConfig { Id = ModelB, Enabled = true },
                            new ModelConfig { Id = ModelC, Enabled = true },
                        },
                    },
                    new ProviderConfig
                    {
                        Id = AlternateProviderId,
                        Name = "备用测试服务商",
                        Enabled = true,
                        BaseUrl = "https://alternate.invalid/v1",
                        Models = new List<ModelConfig>
                        {
                            new ModelConfig { Id = AlternateOnlyModel, Enabled = true },
                        },
                    },
                },
            }
        );
    }

    private AgentOrchestrator BuildOrchestrator(ILlmGatewayClient gateway)
    {
        var policy = new SubPolicySnapshot(_agentService.GetInternal());
        var coordinator = new SubAgentCoordinator(
            _service,
            _budgetService,
            gateway,
            _storage,
            new HostProviderConfigServiceAdapter(_providers),
            null,
            _agentService,
            null
        );
        return new AgentOrchestrator(
            _service,
            _budgetService,
            gateway,
            ToolRoleRegistries.ForMainRole(policy),
            _storage,
            providerConfigService: new HostProviderConfigServiceAdapter(_providers),
            agentConfigService: _agentService,
            coordinator: coordinator,
            subPolicy: policy,
            sink: NullAgentEventSink.Instance,
            agentRole: "main"
        );
    }

    private static QueuedLlmGateway SpawnGateway(string spawnArguments)
    {
        var script = new Queue<Func<UnifiedLlmRequest, List<UnifiedStreamEvent>>>();
        script.Enqueue(_ => new List<UnifiedStreamEvent>
        {
            UnifiedStreamEvent.ToolDone("call_spawn", "spawn_subagent", spawnArguments),
            UnifiedStreamEvent.Completed(),
        });
        script.Enqueue(_ => new List<UnifiedStreamEvent>
        {
            UnifiedStreamEvent.Text("子任务完成。"),
            UnifiedStreamEvent.Completed(),
        });
        return new QueuedLlmGateway(
            script,
            _ => new List<UnifiedStreamEvent>
            {
                UnifiedStreamEvent.Text("主任务收尾。"),
                UnifiedStreamEvent.Completed(),
            }
        );
    }

    [Fact(DisplayName = "子代理继承本轮实际模型，会话元数据保持旧值")]
    public async Task SubInheritsTurnModel_WhenSessionMetadataIsStale()
    {
        SeedProviders();
        var main = await _service.CreateSessionAsync(_workspace.Id, "主", PrimaryProviderId, ModelA);
        var orch = BuildOrchestrator(SpawnGateway("{\"task\":\"并行任务\",\"label\":\"probe\"}"));

        var result = await orch.RunAgentTurnAsync(
            _workspace.Id,
            main.Id,
            "并行任务",
            PrimaryProviderId,
            ModelB
        );

        Assert.True(result.Success);
        var subs = await _service.GetSubSessionsAsync(_workspace.Id, main.Id);
        var sub = Assert.Single(subs);
        Assert.Equal(PrimaryProviderId, sub.ProviderId);
        Assert.Equal(ModelB, sub.ModelId);

        var persistedMain = await _service.GetSessionAsync(_workspace.Id, main.Id);
        Assert.NotNull(persistedMain);
        Assert.Equal(PrimaryProviderId, persistedMain!.ProviderId);
        Assert.Equal(ModelA, persistedMain.ModelId);
    }

    [Fact(DisplayName = "本轮未传模型时子代理沿用会话元数据模型")]
    public async Task SubUsesSessionModel_WhenTurnArgsEmpty()
    {
        SeedProviders();
        var main = await _service.CreateSessionAsync(_workspace.Id, "主", PrimaryProviderId, ModelA);
        var orch = BuildOrchestrator(SpawnGateway("{\"task\":\"并行任务\",\"label\":\"fallback\"}"));

        var result = await orch.RunAgentTurnAsync(_workspace.Id, main.Id, "并行任务");

        Assert.True(result.Success);
        var subs = await _service.GetSubSessionsAsync(_workspace.Id, main.Id);
        var sub = Assert.Single(subs);
        Assert.Equal(PrimaryProviderId, sub.ProviderId);
        Assert.Equal(ModelA, sub.ModelId);
    }

    [Fact(DisplayName = "显式模型覆盖优先于继承的本轮模型")]
    public async Task SpawnModelOverride_WinsOverInherited()
    {
        SeedProviders();
        var main = await _service.CreateSessionAsync(_workspace.Id, "主", PrimaryProviderId, ModelA);
        var orch = BuildOrchestrator(
            SpawnGateway("{\"task\":\"并行任务\",\"label\":\"override\",\"model\":\"model-c\"}")
        );

        var result = await orch.RunAgentTurnAsync(
            _workspace.Id,
            main.Id,
            "并行任务",
            PrimaryProviderId,
            ModelB
        );

        Assert.True(result.Success);
        var subs = await _service.GetSubSessionsAsync(_workspace.Id, main.Id);
        var sub = Assert.Single(subs);
        Assert.Equal(PrimaryProviderId, sub.ProviderId);
        Assert.Equal(ModelC, sub.ModelId);
    }

    [Fact(DisplayName = "仅覆盖服务商时模型沿用本轮模型")]
    public async Task SpawnProviderOnlyOverride_KeepsTurnModel()
    {
        SeedProviders();
        var main = await _service.CreateSessionAsync(_workspace.Id, "主", PrimaryProviderId, ModelA);
        var orch = BuildOrchestrator(
            SpawnGateway(
                "{\"task\":\"并行任务\",\"label\":\"provider\",\"providerId\":\"provider-alternate\"}"
            )
        );

        var result = await orch.RunAgentTurnAsync(
            _workspace.Id,
            main.Id,
            "并行任务",
            PrimaryProviderId,
            ModelB
        );

        Assert.True(result.Success);
        var subs = await _service.GetSubSessionsAsync(_workspace.Id, main.Id);
        var sub = Assert.Single(subs);
        Assert.Equal(AlternateProviderId, sub.ProviderId);
        Assert.Equal(ModelB, sub.ModelId);
    }

    private sealed class QueuedLlmGateway : ILlmGatewayClient
    {
        private readonly Queue<Func<UnifiedLlmRequest, List<UnifiedStreamEvent>>> _script;
        private readonly Func<UnifiedLlmRequest, List<UnifiedStreamEvent>> _fallback;

        public QueuedLlmGateway(
            Queue<Func<UnifiedLlmRequest, List<UnifiedStreamEvent>>> script,
            Func<UnifiedLlmRequest, List<UnifiedStreamEvent>> fallback
        )
        {
            _script = script;
            _fallback = fallback;
        }

        public async IAsyncEnumerable<UnifiedStreamEvent> StreamAsync(
            UnifiedLlmRequest request,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            var events = _script.Count > 0 ? _script.Dequeue()(request) : _fallback(request);
            foreach (var evt in events)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return evt;
            }
        }
    }
}
