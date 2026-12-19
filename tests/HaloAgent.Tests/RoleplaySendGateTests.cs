#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using HaloAgent.Services.Spaces;
using Host.Desktop.Bridge;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 发送门禁桥直调验收：roleplay scope 未就绪时拒绝起轮且不落库；配置齐备后越过门禁；
/// 前后端配置段与错误码契约一致；拒绝路径不降级、不污染工作区历史。全部使用临时数据根。
/// </summary>
public sealed class RoleplaySendGateTests : IDisposable
{
    private const string RpWs = "rp_20261219_sendgate01";
    private const string Sid = "sess_send_gate";

    private readonly string _root;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly RoleplayStorageRoot _rpRoot;
    private readonly SessionRepository _repository;
    private readonly WorkspaceLifecycleGate _gate;
    private readonly WorkspaceSessionService _service;

    public RoleplaySendGateTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpSendGate_" + tag);
        _bootstrapRoot = Path.Combine(Path.GetTempPath(), "HaloRpSendGateBoot_" + tag);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _rpRoot = new RoleplayStorageRoot(_storage);
        _rpRoot.EnsureDatabase(RpWs);
        _repository = new SessionRepository(_storage);
        _gate = new WorkspaceLifecycleGate();
        _service = new WorkspaceSessionService(
            _repository,
            new SessionOperationCoordinator(),
            _gate
        );
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
        try
        {
            if (Directory.Exists(_bootstrapRoot))
                Directory.Delete(_bootstrapRoot, recursive: true);
        }
        catch { }
    }

    private static string ScopedWorkspaceId => RoleplayWorkspaceScope.EncodeWorkspaceId(RpWs);

    private void SeedConfig(bool setupComplete, string? activeCardId)
    {
        using SqliteConnection conn = _rpRoot.OpenConnection(RpWs);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT OR REPLACE INTO session_config(session_id, setup_complete, active_card_id, card_locked, updated_utc)"
            + " VALUES($sid, $setup, $card, 0, $utc);";
        cmd.Parameters.AddWithValue("$sid", Sid);
        cmd.Parameters.AddWithValue("$setup", setupComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$card", (object?)activeCardId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    private HostBridgeFacade NewFacade() => new(null, _storage, workspaceSessionService: _service);

    private SpacePreflightResult RunPreflight()
    {
        ISpaceDefinition def = SpaceRegistry.Instance.Get(SpaceKind.Roleplay);
        using SqliteConnection conn = _rpRoot.OpenConnection(RpWs);
        return def.ValidatePreflight(conn, Sid);
    }

    private long CountRpMessages(string? role = null)
    {
        using SqliteConnection conn = _rpRoot.OpenConnection(RpWs);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = role is null
            ? "SELECT COUNT(*) FROM messages WHERE session_id = $sid;"
            : "SELECT COUNT(*) FROM messages WHERE session_id = $sid AND role = $role;";
        cmd.Parameters.AddWithValue("$sid", Sid);
        if (role is not null)
        {
            cmd.Parameters.AddWithValue("$role", role);
        }
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static long CountWorkspaceMessages(string dbPath, string sessionId)
    {
        using SqliteConnection conn = SessionHistoryDb.OpenConnection(dbPath);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task IncompleteSetup_RejectsBeforeTurnStarts()
    {
        SeedConfig(false, "card_ready");
        var facade = NewFacade();

        BridgeResponse<string> res = await facade.StartAgentTurn(ScopedWorkspaceId, Sid, "hello");

        Assert.False(res.Ok);
        Assert.Equal(HaloErrorCodes.RoleplayConfigRequired, res.Code);
        Assert.False(string.IsNullOrEmpty(res.Message));
        Assert.Equal(0, facade.ActiveTurnCountForTests);
    }

    [Fact]
    public async Task MissingCard_RejectsBeforeTurnStarts()
    {
        SeedConfig(true, null);
        var facade = NewFacade();

        BridgeResponse<string> res = await facade.StartAgentTurn(ScopedWorkspaceId, Sid, "hello");

        Assert.False(res.Ok);
        Assert.Equal(HaloErrorCodes.RoleplayConfigRequired, res.Code);
        Assert.Equal(0, facade.ActiveTurnCountForTests);
    }

    [Fact]
    public async Task ReadyConfig_PassesGate()
    {
        SeedConfig(true, "card_ready");
        Assert.True(RunPreflight().Ok);

        // 持有该 scope 的工作区独占租约：越过门禁后在 lease 处被 WORKSPACE_BUSY 拦下。
        // 既证明门禁已放行（该码只在门禁之后产生），又不启动真实模型轮次。
        using IDisposable? exclusive = await _gate.TryAcquireExclusiveAsync(
            ScopedWorkspaceId,
            TimeSpan.FromSeconds(1)
        );
        Assert.NotNull(exclusive);

        var facade = NewFacade();
        BridgeResponse<string> res = await facade.StartAgentTurn(ScopedWorkspaceId, Sid, "hello");

        Assert.False(res.Ok);
        Assert.NotEqual(HaloErrorCodes.RoleplayConfigRequired, res.Code);
        Assert.Equal("WORKSPACE_BUSY", res.Code);
    }

    [Fact]
    public void ConfigSections_MapOneToOneAcrossFrontendAndBackend()
    {
        // 后端 ConfigSectionKey 语义名 → 前端 ConfigSectionKey 字面量
        // （src/Web.Client/src/features/roleplay/model/spaceConfig.ts）。
        var expected = new Dictionary<ConfigSectionKey, string>
        {
            [ConfigSectionKey.ActiveCard] = "card",
            [ConfigSectionKey.Worldbook] = "worldbook",
            [ConfigSectionKey.Events] = "event",
        };

        ConfigSectionKey[] backendKeys = Enum.GetValues<ConfigSectionKey>();
        Assert.Equal(3, backendKeys.Length);
        Assert.Equal(
            expected.Keys.OrderBy(key => key).ToArray(),
            backendKeys.OrderBy(key => key).ToArray()
        );
        Assert.Equal(
            new[] { "card", "event", "worldbook" },
            expected.Values.OrderBy(value => value, StringComparer.Ordinal).ToArray()
        );
        Assert.Equal(3, expected.Values.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void RoleplayConfigRequired_CodeIsFrozen()
    {
        Assert.Equal("ROLEPLAY_CONFIG_REQUIRED", HaloErrorCodes.RoleplayConfigRequired);
    }

    [Fact]
    public async Task IncompleteConfig_DoesNotWriteAnywhere()
    {
        SeedConfig(false, "card_ready");

        // roleplay 库基线：无消息、无 assistant 消息。
        Assert.Equal(0, CountRpMessages());
        Assert.Equal(0, CountRpMessages("assistant"));

        // coding 工作区：建会话并写入一条种子消息，作为"不破坏会话"基线。
        string projectDir = Path.Combine(_root, "Projects", "Coding");
        Directory.CreateDirectory(projectDir);
        WorkspaceInfo coding = await _service.AddOrUpdateWorkspaceAsync(projectDir, "编码工作区");
        SessionMetadata codingSession = await _service.CreateSessionAsync(coding.Id, "编码会话");
        await _service.AppendSessionMessageAsync(
            coding.Id,
            codingSession.Id,
            UnifiedChatMessage.User("seed")
        );

        string codingDb = _storage.GetWorkspaceDbPath(coding.Id);
        long before = CountWorkspaceMessages(codingDb, codingSession.Id);
        Assert.Equal(1, before);

        var facade = NewFacade();
        BridgeResponse<string> res = await facade.StartAgentTurn(ScopedWorkspaceId, Sid, "hello");
        Assert.Equal(HaloErrorCodes.RoleplayConfigRequired, res.Code);

        // roleplay 库未追加 assistant 消息，也未落任何消息；coding 工作区历史不变，
        // 且 rp 会话 id 未泄漏进编码库（无降级写入）。
        Assert.Equal(0, CountRpMessages());
        Assert.Equal(0, CountRpMessages("assistant"));
        Assert.Equal(before, CountWorkspaceMessages(codingDb, codingSession.Id));
        Assert.Equal(0, CountWorkspaceMessages(codingDb, Sid));
    }
}
