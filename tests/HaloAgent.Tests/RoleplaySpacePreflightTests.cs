#nullable enable
using System;
using System.IO;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Spaces;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 发送前置门禁验收：roleplay 定义从 session_config 逐项判据；null/坏连接一律 fail-closed；
/// 未知 kind 回退 Workbench 且恒放行。只用临时数据根。
/// </summary>
public sealed class RoleplaySpacePreflightTests : IDisposable
{
    private const string RpWs = "rp_20261216_preflight01";
    private const string Sid = "sess_preflight";

    private readonly string _root;
    private readonly StoragePathManager _storage;
    private readonly RoleplayStorageRoot _rpRoot;

    public RoleplaySpacePreflightTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpPreflight_" + tag);
        Directory.CreateDirectory(_root);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_root, "boot.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _rpRoot = new RoleplayStorageRoot(_storage);
        _rpRoot.EnsureDatabase(RpWs);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch { }
    }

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

    private SpacePreflightResult RunPreflight()
    {
        ISpaceDefinition def = SpaceRegistry.Instance.Get(SpaceKind.Roleplay);
        using SqliteConnection conn = _rpRoot.OpenConnection(RpWs);
        return def.ValidatePreflight(conn, Sid);
    }

    [Fact]
    public void ReadyConfig_IsAllowed()
    {
        SeedConfig(true, "card_ready");
        SpacePreflightResult result = RunPreflight();
        Assert.True(result.Ok);
        Assert.Empty(result.Missing);
    }

    [Fact]
    public void MissingCard_IsRejected()
    {
        SeedConfig(true, null);
        SpacePreflightResult result = RunPreflight();
        Assert.False(result.Ok);
        Assert.Contains(ConfigSectionKey.ActiveCard, result.Missing);
    }

    [Fact]
    public void SetupIncomplete_IsRejected()
    {
        SeedConfig(false, "card_ready");
        SpacePreflightResult result = RunPreflight();
        Assert.False(result.Ok);
        Assert.Contains(ConfigSectionKey.Worldbook, result.Missing);
        Assert.Contains(ConfigSectionKey.Events, result.Missing);
    }

    [Fact]
    public void NullConnection_FailsClosed()
    {
        ISpaceDefinition def = SpaceRegistry.Instance.Get(SpaceKind.Roleplay);
        SpacePreflightResult result = def.ValidatePreflight(null, Sid);
        Assert.False(result.Ok);
        Assert.Equal(3, result.Missing.Count);
    }

    [Fact]
    public void UnknownKind_FallsBackToWorkbench_AndAlwaysAllowed()
    {
        ISpaceDefinition def = SpaceRegistry.Instance.Get((SpaceKind)999);
        Assert.Equal(SpaceKind.Workbench, def.Kind);
        Assert.True(def.ValidatePreflight(null, Sid).Ok);
    }

    [Fact]
    public void RoleplayCapabilities_AreDeclared()
    {
        ISpaceDefinition def = SpaceRegistry.Instance.Get(SpaceKind.Roleplay);
        Assert.Equal(ToolPolicyKind.None, def.Capabilities.ToolPolicy);
        Assert.True(def.Capabilities.RequiresPreflight);
        Assert.Equal(4, def.Capabilities.DomainTools.Count);
        Assert.Equal(ViewKey.Roleplay, def.Capabilities.ViewKey);
    }
}
