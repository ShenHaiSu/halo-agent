#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Bridge;
using Host.Desktop.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>空间会话宿主桥：新建、列举、配置读写、锁定拒写与提示词预览的落库语义。</summary>
public sealed class SpaceSessionHostBridgeTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storageManager;
    private readonly HostBridgeFacade _bridge;

    public SpaceSessionHostBridgeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceSessionBridgeTests_{Guid.NewGuid():N}");
        _bootstrapRoot = Path.Combine(
            Path.GetTempPath(),
            $"SpaceSessionBridgeBootstrap_{Guid.NewGuid():N}"
        );
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storageManager = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _bridge = new HostBridgeFacade(null, _storageManager);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
            if (Directory.Exists(_bootstrapRoot))
                Directory.Delete(_bootstrapRoot, recursive: true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }

    [Fact]
    public async Task CreateSpaceSessionProducesPrefixedIdAndConfigRow()
    {
        BridgeResponse<SpaceInstanceDto> res = await _bridge.CreateSpaceSession(
            new SpaceSessionCreateRequest { Title = "新角色扮演空间" }
        );

        Assert.True(res.Ok, res.Message);
        Assert.NotNull(res.Data);
        Assert.StartsWith("rp_", res.Data!.SessionId, StringComparison.Ordinal);
        Assert.Equal("新角色扮演空间", res.Data.Title);
        Assert.False(res.Data.SetupComplete);
        Assert.False(res.Data.CardLocked);

        var root = new RoleplayStorageRoot(_storageManager);
        Assert.True(File.Exists(root.GetDbPath(res.Data.SessionId)));
        var storage = new RoleplayStorage(root, res.Data.SessionId);
        Assert.NotNull(await storage.ReadSetupCompleteAsync(res.Data.SessionId));
    }

    [Fact]
    public async Task ListSpaceSessionsReturnsEmptyThenNewlyCreated()
    {
        BridgeResponse<SpaceInstanceDto[]> empty = await _bridge.ListSpaceSessions();
        Assert.True(empty.Ok, empty.Message);
        Assert.Empty(empty.Data!);

        BridgeResponse<SpaceInstanceDto> created = await _bridge.CreateSpaceSession(
            new SpaceSessionCreateRequest()
        );
        BridgeResponse<SpaceInstanceDto[]> list = await _bridge.ListSpaceSessions();
        Assert.True(list.Ok, list.Message);
        Assert.Single(list.Data!);
        Assert.Equal(created.Data!.SessionId, list.Data![0].SessionId);
    }

    [Fact]
    public async Task GetSpaceConfigReadsBackMetadataAndWorldbookOrder()
    {
        BridgeResponse<SpaceInstanceDto> created = await _bridge.CreateSpaceSession(
            new SpaceSessionCreateRequest()
        );
        string sessionId = created.Data!.SessionId;

        BridgeResponse<SpaceConfigDto> saved = await _bridge.SaveSpaceConfig(
            new SaveSpaceConfigRequest
            {
                SessionId = sessionId,
                CardMetadata = new RoleplayCardMetadataDto
                {
                    DisplayName = "测试角色",
                    Tags = new[] { "tag1", "tag2" },
                    Note = "备注",
                },
                WorldbookOrder = new[] { "e1", "e2" },
                SetupComplete = true,
            }
        );
        Assert.True(saved.Ok, saved.Message);

        BridgeResponse<SpaceConfigDto> got = await _bridge.GetSpaceConfig(sessionId);
        Assert.True(got.Ok, got.Message);
        Assert.Equal(sessionId, got.Data!.SessionId);
        Assert.True(got.Data.SetupComplete);
        Assert.Equal("测试角色", got.Data.CardMetadata!.DisplayName);
        Assert.Equal(new[] { "tag1", "tag2" }, got.Data.CardMetadata.Tags);
        Assert.Equal(new[] { "e1", "e2" }, got.Data.WorldbookOrder);
    }

    [Fact]
    public async Task SaveSpaceConfigRejectsCardChangeWhenLocked()
    {
        BridgeResponse<SpaceInstanceDto> created = await _bridge.CreateSpaceSession(
            new SpaceSessionCreateRequest()
        );
        string sessionId = created.Data!.SessionId;
        var root = new RoleplayStorageRoot(_storageManager);
        var storage = new RoleplayStorage(root, sessionId);
        Assert.Equal(1, await storage.TryLockCardAsync(sessionId, null, null));

        BridgeResponse<SpaceConfigDto> res = await _bridge.SaveSpaceConfig(
            new SaveSpaceConfigRequest { SessionId = sessionId, ActiveCardId = "card_new" }
        );
        Assert.False(res.Ok);
        Assert.Equal(HaloErrorCodes.RoleplayCardLocked, res.Code);
    }

    [Fact]
    public async Task PreviewSpacePromptReportsMissingWithoutPersisting()
    {
        BridgeResponse<SpaceInstanceDto> created = await _bridge.CreateSpaceSession(
            new SpaceSessionCreateRequest()
        );
        string sessionId = created.Data!.SessionId;

        BridgeResponse<SpacePromptPreviewDto> res = await _bridge.PreviewSpacePrompt(
            new PreviewSpacePromptRequest { SessionId = sessionId }
        );
        Assert.True(res.Ok, res.Message);
        Assert.False(res.Data!.Ready);
        Assert.Contains("activeCard", res.Data.Missing);
        Assert.Contains("worldbook", res.Data.Missing);

        BridgeResponse<SpaceConfigDto> got = await _bridge.GetSpaceConfig(sessionId);
        Assert.False(got.Data!.SetupComplete);
    }

    [Fact]
    public void SpaceSessionMethodsReturnTaskWrappedBridgeResponse()
    {
        string[] names =
        {
            "CreateSpaceSession",
            "ListSpaceSessions",
            "GetSpaceConfig",
            "SaveSpaceConfig",
            "PreviewSpacePrompt",
        };
        foreach (string name in names)
        {
            var method = typeof(HostBridgeFacade).GetMethod(name);
            Assert.NotNull(method);
            Assert.True(
                method!.ReturnType.IsGenericType
                    && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>),
                $"{name} 必须返回 Task<T>"
            );
            Type payload = method.ReturnType.GetGenericArguments()[0];
            Assert.True(
                payload.IsGenericType
                    && payload.GetGenericTypeDefinition() == typeof(BridgeResponse<>),
                $"{name} 必须以 BridgeResponse<T> 封装"
            );
        }
    }
}
