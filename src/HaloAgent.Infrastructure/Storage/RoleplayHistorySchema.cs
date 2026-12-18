using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演独立库的结构基线：核心四表三索引与工作区库共用，配置与快照表为本库专属。
/// 独立库使用自己的版本序列（user_version=1），不读写工作区库的版本标记，
/// 也不对工作区库做任何结构变更与版本提升。
/// </summary>
public static class RoleplayHistorySchema
{
    /// <summary>独立库结构版本：首版为 1，与工作区库版本完全独立。</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>返回独立库全部建表语句：共享核心表 + 角色扮演专属表与索引。</summary>
    public static string BuildCreateSql() =>
        HistoryCoreDdl.BuildTablesSql()
        + "CREATE TABLE IF NOT EXISTS session_config("
        + "session_id TEXT PRIMARY KEY,"
        + "setup_complete INTEGER NOT NULL DEFAULT 0,"
        + "active_card_id TEXT,"
        + "card_locked INTEGER NOT NULL DEFAULT 0,"
        + "state_json TEXT,"
        + "worldbook_order_json TEXT,"
        + "card_display_name TEXT,"
        + "card_avatar_ref TEXT,"
        + "card_tags_json TEXT,"
        + "card_note TEXT,"
        + "branch_anchor_snapshot_id TEXT,"
        + "branch_source_json TEXT,"
        + "updated_utc TEXT NOT NULL"
        + ");"
        + "CREATE TABLE IF NOT EXISTS cards("
        + "card_id TEXT PRIMARY KEY,"
        + "name TEXT NOT NULL,"
        + "description TEXT,"
        + "personality TEXT,"
        + "scenario TEXT,"
        + "first_message TEXT,"
        + "example_dialogue TEXT,"
        + "source_kind TEXT,"
        + "source_blob_ref TEXT,"
        + "imported_utc TEXT NOT NULL"
        + ");"
        + "CREATE TABLE IF NOT EXISTS worldbook("
        + "entry_id TEXT PRIMARY KEY,"
        + "session_id TEXT NOT NULL,"
        + "source TEXT,"
        + "card_id TEXT,"
        + "key TEXT NOT NULL,"
        + "content TEXT,"
        + "order_no INTEGER NOT NULL DEFAULT 0,"
        + "enabled INTEGER NOT NULL DEFAULT 1,"
        + "version INTEGER NOT NULL DEFAULT 1,"
        + "updated_utc TEXT NOT NULL"
        + ");"
        + "CREATE TABLE IF NOT EXISTS events("
        + "event_id TEXT PRIMARY KEY,"
        + "session_id TEXT NOT NULL,"
        + "happened_utc TEXT NOT NULL,"
        + "summary TEXT,"
        + "tag TEXT,"
        + "seq INTEGER NOT NULL DEFAULT 0,"
        + "source TEXT,"
        + "origin_turn_id TEXT,"
        + "origin_call_id TEXT"
        + ");"
        + "CREATE TABLE IF NOT EXISTS worldbook_change_log("
        + "change_id TEXT PRIMARY KEY,"
        + "session_id TEXT NOT NULL,"
        + "source TEXT,"
        + "op TEXT NOT NULL,"
        + "target_id TEXT,"
        + "before_json TEXT,"
        + "after_json TEXT,"
        + "origin_turn_id TEXT,"
        + "origin_call_id TEXT,"
        + "changed_utc TEXT NOT NULL"
        + ");"
        + "CREATE TABLE IF NOT EXISTS turn_snapshot("
        + "snapshot_id TEXT PRIMARY KEY,"
        + "session_id TEXT NOT NULL,"
        + "turn_id TEXT NOT NULL,"
        + "snapshot_seq INTEGER NOT NULL,"
        + "kind TEXT NOT NULL CHECK(kind IN ('baseline','turn_end','branch_baseline')),"
        + "source_snapshot_id TEXT,"
        + "content_hash TEXT,"
        + "worldbook_json TEXT,"
        + "events_json TEXT,"
        + "state_json TEXT,"
        + "active_card_id TEXT,"
        + "card_locked INTEGER NOT NULL DEFAULT 0,"
        + "setup_complete INTEGER NOT NULL DEFAULT 0,"
        + "provider_id TEXT,"
        + "model_id TEXT,"
        + "schema_version INTEGER NOT NULL DEFAULT 1,"
        + "created_utc TEXT NOT NULL,"
        + "UNIQUE (session_id, snapshot_seq),"
        + "UNIQUE (session_id, turn_id)"
        + ");"
        + "CREATE INDEX IF NOT EXISTS idx_worldbook_session ON worldbook(session_id, order_no);"
        + "CREATE INDEX IF NOT EXISTS idx_snapshot_source ON turn_snapshot(source_snapshot_id);";

    /// <summary>
    /// 在给定连接上建独立库并对齐版本。空库允许初始化写版本 1；
    /// 已有业务表但版本不是 1 的库一律拒绝（含被误开的工作区 v3 库），不做迁移与静默兼容。
    /// </summary>
    public static void EnsureSchema(SqliteConnection conn)
    {
        if (conn == null)
        {
            throw new ArgumentNullException(nameof(conn));
        }

        bool hasBusinessTables = HasAnyBusinessTable(conn);
        int current = ReadUserVersion(conn);
        if (hasBusinessTables && current != CurrentFormatVersion)
        {
            throw new UnsupportedFormatException(
                "Unsupported roleplay library version "
                    + current
                    + ", expected "
                    + CurrentFormatVersion
                    + "."
            );
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = BuildCreateSql();
            cmd.ExecuteNonQuery();
        }

        using (var version = conn.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version = " + CurrentFormatVersion + ";";
            version.ExecuteNonQuery();
        }
    }

    private static int ReadUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? value = cmd.ExecuteScalar();
        if (value == null || value == DBNull.Value)
        {
            return 0;
        }

        try
        {
            return Convert.ToInt32(value);
        }
        catch
        {
            return 0;
        }
    }

    private static bool HasAnyBusinessTable(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'"
            + " AND name IN ('sessions','messages','blocks','turns',"
            + "'session_config','cards','worldbook','events',"
            + "'worldbook_change_log','turn_snapshot');";
        object? value = cmd.ExecuteScalar();
        if (value == null || value == DBNull.Value)
        {
            return false;
        }

        try
        {
            return Convert.ToInt32(value) > 0;
        }
        catch
        {
            return false;
        }
    }
}
