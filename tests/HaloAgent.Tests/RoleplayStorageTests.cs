#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 角色扮演独立存储地基验收：独立库建读、版本隔离、fail-closed、白名单迁移与身份命名空间。
/// 只使用临时数据根，不触碰任何存量工作区库。
/// </summary>
public sealed class RoleplayStorageTests : IDisposable
{
    private const string RpWs = "rp_20261216_abcdef123456";
    private const string SessionId = "sess_roleplay";

    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly string _targetRoot;
    private readonly StoragePathManager _storage;
    private readonly RoleplayStorageRoot _root;
    private readonly RoleplayStoreFactory _factory;
    private readonly SessionHistoryDb _workspaceDb;

    public RoleplayStorageTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _tempRoot = Path.Combine(Path.GetTempPath(), "HaloRoleplayStore_" + tag);
        _bootstrapRoot = Path.Combine(Path.GetTempPath(), "HaloRoleplayBoot_" + tag);
        _targetRoot = Path.Combine(Path.GetTempPath(), "HaloRoleplayMoved_" + tag);
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);

        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _root = new RoleplayStorageRoot(_storage);
        _factory = new RoleplayStoreFactory(_storage);
        _workspaceDb = new SessionHistoryDb(_storage);
    }

    public void Dispose()
    {
        foreach (string dir in new[] { _tempRoot, _bootstrapRoot, _targetRoot })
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

    private static int ReadVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static int CountObjects(SqliteConnection conn, string type, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = $type AND name = $name;";
        cmd.Parameters.AddWithValue("$type", type);
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static byte[] FileHash(string path) => SHA256.HashData(File.ReadAllBytes(path));

    [Fact(DisplayName = "独立库建读一轮：版本 1、六表两索引齐全、写入读回成功")]
    public void IndependentLibrary_RoundTripsWithOwnVersion()
    {
        var store = (RoleplayStorage)_factory.Create(RpWs);
        string dbPath = store.EnsureDatabase();

        Assert.True(File.Exists(dbPath));
        Assert.Equal(Path.Combine(_storage.RoleplayDirectory, RpWs, "history.db"), dbPath);

        using (var conn = store.OpenConnection())
        {
            Assert.Equal(1, ReadVersion(conn));
            foreach (
                string table in new[]
                {
                    "sessions",
                    "messages",
                    "blocks",
                    "turns",
                    "session_config",
                    "cards",
                    "worldbook",
                    "events",
                    "worldbook_change_log",
                    "turn_snapshot",
                }
            )
            {
                Assert.Equal(1, CountObjects(conn, "table", table));
            }

            Assert.Equal(1, CountObjects(conn, "index", "idx_worldbook_session"));
            Assert.Equal(1, CountObjects(conn, "index", "idx_snapshot_source"));
            Assert.Equal("wal", ReadPragmaText(conn, "PRAGMA journal_mode;"));
            Assert.Equal(5000, ReadPragmaInt(conn, "PRAGMA busy_timeout;"));

            using var insert = conn.CreateCommand();
            insert.CommandText =
                "INSERT INTO session_config(session_id, setup_complete, updated_utc)"
                + " VALUES ($sid, 1, '2026-12-16T00:00:00Z');"
                + "INSERT INTO cards(card_id, name, imported_utc)"
                + " VALUES ($cid, 'card', '2026-12-16T00:00:00Z');"
                + "INSERT INTO turn_snapshot(snapshot_id, session_id, turn_id, snapshot_seq, kind, created_utc)"
                + " VALUES ($snap, $sid, 'turn-1', 1, 'baseline', '2026-12-16T00:00:00Z');";
            insert.Parameters.AddWithValue("$sid", SessionId);
            insert.Parameters.AddWithValue("$cid", "card-1");
            insert.Parameters.AddWithValue("$snap", "snap-1");
            insert.ExecuteNonQuery();
        }

        using (var conn = store.OpenConnection())
        {
            using var read = conn.CreateCommand();
            read.CommandText =
                "SELECT (SELECT setup_complete FROM session_config WHERE session_id = $sid)"
                + " || ',' || (SELECT name FROM cards WHERE card_id = 'card-1')"
                + " || ',' || (SELECT kind FROM turn_snapshot WHERE snapshot_id = 'snap-1');";
            read.Parameters.AddWithValue("$sid", SessionId);
            Assert.Equal("1,card,baseline", Convert.ToString(read.ExecuteScalar()));
        }
    }

    private static string ReadPragmaText(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static int ReadPragmaInt(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact(DisplayName = "现有工作区库版本与建表语句抽离前后逐字节一致")]
    public void WorkspaceLibrary_StaysByteIdentical()
    {
        string ws = "ws_hash_baseline";
        string v3Path = _workspaceDb.EnsureWorkspaceDatabase(ws);
        byte[] before = FileHash(v3Path);

        var store = (RoleplayStorage)_factory.Create(RpWs);
        store.EnsureDatabase();

        byte[] after = FileHash(v3Path);
        Assert.Equal(before, after);
        Assert.Equal(3, WorkspaceHistorySchema.CurrentFormatVersion);
        Assert.Equal(1, RoleplayHistorySchema.CurrentFormatVersion);
        Assert.Equal(ExpectedCoreDdl, HistoryCoreDdl.BuildTablesSql());
        Assert.Equal(ExpectedCoreDdl, WorkspaceHistorySchema.BuildCreateSql());
        Assert.Equal(WorkspaceHistorySchema.BuildCreateSql(), HistoryCoreDdl.BuildTablesSql());
    }

    [Fact(DisplayName = "fail-closed：工作区校验拒绝独立库，独立库校验拒绝工作区库")]
    public void CrossLibraryOpen_IsRejected()
    {
        var store = (RoleplayStorage)_factory.Create(RpWs);
        string roleplayPath = store.EnsureDatabase();

        using (var conn = SessionHistoryDb.OpenConnection(roleplayPath))
        {
            Assert.Throws<UnsupportedFormatException>(
                () => WorkspaceHistorySchema.EnsureSchema(conn)
            );
        }

        string workspacePath = _workspaceDb.EnsureWorkspaceDatabase("ws_for_roleplay_probe");
        using (var conn = SessionHistoryDb.OpenConnection(workspacePath))
        {
            Assert.Throws<UnsupportedFormatException>(
                () => RoleplayHistorySchema.EnsureSchema(conn)
            );
        }
    }

    [Fact(DisplayName = "白名单与迁移：roleplay 随数据根迁移，占用统计只读不写库")]
    public async Task Whitelist_AndMigration_FollowRoleplayDirectory()
    {
        Assert.Contains("roleplay", StoragePathManager.ManagedSubDirectoryNames);
        Assert.Contains("roleplay", StoragePathManager.MigratableSubDirectoryNames);
        Assert.Equal("roleplay", _factory.StorageSubDirectory);
        Assert.True(Directory.Exists(_storage.RoleplayDirectory));

        var store = (RoleplayStorage)_factory.Create(RpWs);
        string sourceDb = store.EnsureDatabase();
        byte[] before = FileHash(sourceDb);

        Assert.Contains(
            _storage.GetStorageBreakdown().Items,
            item => string.Equals(item.Name, "roleplay", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Equal(before, FileHash(sourceDb));

        var result = await _storage.ChangeDataRootAsync(_targetRoot, migrateExistingData: true);
        Assert.True(result.Success, result.Message);

        string movedDb = Path.Combine(_targetRoot, "roleplay", RpWs, "history.db");
        Assert.True(File.Exists(movedDb));
        Assert.Equal(before, FileHash(movedDb));
    }

    [Fact(DisplayName = "身份命名空间：rp: scope 编解码与 rp_ 前缀断言集中生效")]
    public void IdentityNamespace_UsesSinglePrefixRule()
    {
        Assert.Equal("rp:", RoleplayWorkspaceScope.ScopePrefix);
        Assert.Equal("rp_", RoleplayWorkspaceScope.WorkspaceIdPrefix);

        string scope = RoleplayWorkspaceScope.EncodeWorkspaceId(RpWs);
        Assert.Equal("rp:" + RpWs, scope);
        Assert.True(RoleplayWorkspaceScope.TryDecodeWorkspaceId(scope, out string decoded));
        Assert.Equal(RpWs, decoded);
        Assert.Equal(RpWs, RoleplayWorkspaceScope.DecodeWorkspaceId(scope));

        Assert.False(RoleplayWorkspaceScope.TryDecodeWorkspaceId("ws_plain", out _));
        Assert.False(RoleplayWorkspaceScope.TryDecodeWorkspaceId("rp:ws_plain", out _));
        Assert.Throws<ArgumentException>(
            () => RoleplayWorkspaceScope.DecodeWorkspaceId("ws_plain")
        );
        Assert.Throws<ArgumentException>(() => new RoleplayStorage(_root, "ws_plain"));
        Assert.Throws<ArgumentException>(() => new RoleplayStorage(_root, "rp:ws_plain"));
        Assert.Equal(RpWs, new RoleplayStorage(_root, RpWs).SpaceInstanceId);
    }

    /// <summary>抽离前的共享建表语句原文，锁死 DDL 逐字节不漂移。</summary>
    private const string ExpectedCoreDdl =
        "CREATE TABLE IF NOT EXISTS sessions("
        + "session_id TEXT PRIMARY KEY,"
        + "storage_format INTEGER NOT NULL,"
        + "session_kind TEXT NOT NULL CHECK(session_kind IN ('main','sub','archived')),"
        + "created_utc TEXT NOT NULL"
        + ");"
        + "CREATE TABLE IF NOT EXISTS messages("
        + "session_id TEXT NOT NULL,"
        + "seq INTEGER NOT NULL,"
        + "id TEXT NOT NULL,"
        + "role TEXT NOT NULL,"
        + "content TEXT,"
        + "reasoning TEXT,"
        + "tool_calls_json TEXT,"
        + "tool_call_id TEXT,"
        + "name TEXT,"
        + "images_json TEXT,"
        + "input_tokens INT,"
        + "output_tokens INT,"
        + "cached_tokens INT,"
        + "kind TEXT,"
        + "meta_json TEXT,"
        + "created_utc TEXT NOT NULL,"
        + "PRIMARY KEY (session_id, seq),"
        + "UNIQUE (session_id, id)"
        + ");"
        + "CREATE TABLE IF NOT EXISTS blocks("
        + "session_id TEXT NOT NULL,"
        + "block_id TEXT PRIMARY KEY,"
        + "turn_id TEXT NOT NULL,"
        + "iter INT NOT NULL,"
        + "seq INT NOT NULL,"
        + "kind TEXT NOT NULL CHECK(kind IN ('reasoning','text','tool_call','tool_result')),"
        + "tag TEXT NOT NULL CHECK(tag IN ('process','final')),"
        + "call_id TEXT,"
        + "function_name TEXT,"
        + "success INTEGER,"
        + "char_count INT NOT NULL DEFAULT 0,"
        + "preview TEXT NOT NULL DEFAULT '',"
        + "content TEXT NOT NULL DEFAULT '',"
        + "content_ref TEXT,"
        + "truncated INT NOT NULL DEFAULT 0"
        + ");"
        + "CREATE TABLE IF NOT EXISTS turns("
        + "session_id TEXT NOT NULL,"
        + "turn_id TEXT PRIMARY KEY,"
        + "turn_seq INTEGER NOT NULL,"
        + "iter_end INT NOT NULL,"
        + "user_preview TEXT NOT NULL DEFAULT '',"
        + "user_content TEXT NOT NULL DEFAULT '',"
        + "final_block_id TEXT,"
        + "blocks INT NOT NULL DEFAULT 0,"
        + "tools INT NOT NULL DEFAULT 0,"
        + "failed INT NOT NULL DEFAULT 0,"
        + "duration_ms INT NOT NULL DEFAULT 0,"
        + "chars INT NOT NULL DEFAULT 0,"
        + "status TEXT NOT NULL DEFAULT 'completed'"
        + " CHECK(status IN ('completed','truncated','cancelled','error')),"
        + "last_request_id TEXT NOT NULL DEFAULT '',"
        + "error_code TEXT,"
        + "error_message TEXT,"
        + "http_status INTEGER,"
        + "kind TEXT NOT NULL DEFAULT 'turn',"
        + "removed_messages INT NOT NULL DEFAULT 0,"
        + "updated_at TEXT NOT NULL,"
        + "UNIQUE (session_id, turn_seq)"
        + ");"
        + "CREATE INDEX IF NOT EXISTS ix_blocks_turn_seq ON blocks(session_id, turn_id, seq);"
        + "CREATE INDEX IF NOT EXISTS ix_blocks_call ON blocks(session_id, call_id) WHERE call_id IS NOT NULL;"
        + "CREATE INDEX IF NOT EXISTS ix_messages_kind ON messages(session_id, kind) WHERE kind IS NOT NULL;";
}
