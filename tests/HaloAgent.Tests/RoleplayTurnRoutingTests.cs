#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// turn 链 scope 分流验收：路径计算收敛到单一纯函数，roleplay 消息的读写落独立库，
/// coding 工作区与非法 scope 逐字节保持原路径。全部使用临时数据根。
/// </summary>
public sealed class RoleplayTurnRoutingTests : IDisposable
{
    private const string RpWs = "rp_20261220_routing01";
    private const string SessionId = "sess_roleplay_turn";

    private readonly string _root;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly SessionRepository _repository;

    public RoleplayTurnRoutingTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpTurnRoute_" + tag);
        _bootstrapRoot = Path.Combine(Path.GetTempPath(), "HaloRpTurnRouteBoot_" + tag);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _repository = new SessionRepository(_storage);
    }

    public void Dispose()
    {
        foreach (string dir in new[] { _root, _bootstrapRoot })
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            { /* 忽略测试临时目录清理异常 */
            }
        }
    }

    [Fact(DisplayName = "turn 库路径按 scope 分流：合法 rp: 落独立库，普通与非法 scope 落工作区库")]
    public void TurnDbPathRoutesByScope()
    {
        string scope = RoleplayWorkspaceScope.EncodeWorkspaceId(RpWs);
        Assert.Equal(
            Path.Combine(_storage.RoleplayDirectory, RpWs, "history.db"),
            _storage.GetTurnDbPath(scope)
        );
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, "ws_normal", "history.db"),
            _storage.GetTurnDbPath("ws_normal")
        );
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, "rp:notrp", "history.db"),
            _storage.GetTurnDbPath("rp:notrp")
        );

        // 经 SessionHistoryDb 转发的路径与纯函数一致。
        var db = new SessionHistoryDb(_storage);
        Assert.Equal(_storage.GetTurnDbPath(scope), db.GetTurnDbPath(scope));
        Assert.Equal(_storage.GetWorkspaceDbPath("ws_normal"), db.GetTurnDbPath("ws_normal"));
    }

    [Fact(DisplayName = "roleplay scope 追加消息落独立库，sessions 下无 rp: 目录且独立库版本不变")]
    public async Task RoleplayTurnWritesToIndependentDb()
    {
        string scope = RoleplayWorkspaceScope.EncodeWorkspaceId(RpWs);
        string dbPath = new RoleplayStorageRoot(_storage).EnsureDatabase(RpWs);

        await _repository.AppendMessageAsync(
            scope,
            SessionId,
            new UnifiedChatMessage
            {
                Id = "msg_roleplay_user",
                Role = "user",
                Content = "你好，这是角色扮演的第一条消息",
                CreatedAtUtc = DateTime.UtcNow
            }
        );

        Assert.True(File.Exists(dbPath));
        using (var conn = SessionHistoryDb.OpenConnection(dbPath))
        {
            using var count = conn.CreateCommand();
            count.CommandText =
                "SELECT COUNT(*) FROM messages WHERE session_id = $sid AND id = $id;";
            count.Parameters.AddWithValue("$sid", SessionId);
            count.Parameters.AddWithValue("$id", "msg_roleplay_user");
            Assert.Equal(1L, Convert.ToInt64(count.ExecuteScalar()));

            using var version = conn.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            Assert.Equal(
                RoleplayHistorySchema.CurrentFormatVersion,
                Convert.ToInt32(version.ExecuteScalar())
            );
        }

        // 历史读同样经分流点：从独立库读回，而不是 sessions/ 下的空库。
        var readBack = await _repository.GetMessagesAsync(scope, SessionId);
        Assert.Contains(readBack, m => m.Id == "msg_roleplay_user");

        // 工作区根下不得出现 rp: 目录，也不得产生任何 rp_ 消息孤儿库。
        if (Directory.Exists(_storage.SessionsDirectory))
        {
            Assert.DoesNotContain(
                Directory.GetDirectories(_storage.SessionsDirectory),
                dir => Path.GetFileName(dir).Contains("rp:", StringComparison.Ordinal)
            );
        }
        Assert.False(File.Exists(_storage.GetWorkspaceDbPath(scope)));
    }
}
