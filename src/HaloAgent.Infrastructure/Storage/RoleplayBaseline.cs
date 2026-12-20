using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>ready 配置落盘时同时建立 seq=0 基线，避免先有配置后无可用快照。</summary>
internal static class RoleplayBaseline
{
    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, };

    internal static async Task<int> EnsureSessionConfigAsync(
        RoleplayStorage storage,
        string sessionId,
        string? activeCardId,
        bool setupComplete,
        CancellationToken ct
    )
    {
        if (storage == null)
        {
            throw new ArgumentNullException(nameof(storage));
        }
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new ArgumentException("会话标识不能为空", nameof(sessionId));
        }

        await Task.Yield();
        storage.EnsureDatabase();
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        try
        {
            ct.ThrowIfCancellationRequested();
            string utc = DateTime.UtcNow.ToString("o");
            using (var session = conn.CreateCommand())
            {
                session.Transaction = tx;
                session.CommandText =
                    "INSERT OR IGNORE INTO sessions(session_id, storage_format, session_kind, created_utc)"
                    + " VALUES($sid, 1, 'main', $utc);";
                session.Parameters.AddWithValue("$sid", sessionId);
                session.Parameters.AddWithValue("$utc", utc);
                session.ExecuteNonQuery();
            }

            int inserted;
            using (var config = conn.CreateCommand())
            {
                config.Transaction = tx;
                config.CommandText =
                    "INSERT INTO session_config(session_id, setup_complete, active_card_id, card_locked, updated_utc)"
                    + " VALUES($sid, $setup, $card, 0, $utc)"
                    + " ON CONFLICT(session_id) DO NOTHING;";
                config.Parameters.AddWithValue("$sid", sessionId);
                config.Parameters.AddWithValue("$setup", setupComplete ? 1 : 0);
                config.Parameters.AddWithValue("$card", (object?)activeCardId ?? DBNull.Value);
                config.Parameters.AddWithValue("$utc", utc);
                inserted = config.ExecuteNonQuery();
            }

            if (!HasBaseline(conn, tx, sessionId) && IsSessionReady(conn, tx, sessionId))
            {
                WriteBaseline(conn, tx, sessionId, utc);
            }
            tx.Commit();
            return inserted;
        }
        catch
        {
            try
            {
                tx.Rollback();
            }
            catch
            {
                // 回滚失败仍保持 fail-closed。
            }
            throw;
        }
    }

    private static bool IsSessionReady(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sessionId
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT setup_complete FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        object? value = cmd.ExecuteScalar();
        return value != null && value != DBNull.Value && Convert.ToInt32(value) == 1;
    }

    private static bool HasBaseline(SqliteConnection conn, SqliteTransaction tx, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT COUNT(*) FROM turn_snapshot WHERE session_id=$sid AND snapshot_seq=0"
            + " AND kind IN ('baseline','branch_baseline');";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static void WriteBaseline(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sessionId,
        string utc
    )
    {
        string? activeCardId = null;
        bool setupComplete = false;
        bool cardLocked = false;
        using (var config = conn.CreateCommand())
        {
            config.Transaction = tx;
            config.CommandText =
                "SELECT active_card_id, setup_complete, card_locked FROM session_config WHERE session_id=$sid;";
            config.Parameters.AddWithValue("$sid", sessionId);
            using SqliteDataReader reader = config.ExecuteReader();
            if (reader.Read())
            {
                activeCardId = reader.IsDBNull(0) ? null : reader.GetString(0);
                setupComplete = reader.GetInt32(1) != 0;
                cardLocked = reader.GetInt32(2) != 0;
            }
        }

        var worldbook = ReadWorldbook(conn, tx, sessionId);
        var events = ReadEvents(conn, tx, sessionId);
        string? fingerprint = ReadCardFingerprint(conn, tx, activeCardId);
        string baselineTurnId = "baseline:" + sessionId;
        var state = new BaselineState(
            worldbook,
            events,
            setupComplete,
            cardLocked,
            activeCardId,
            fingerprint,
            sessionId,
            baselineTurnId,
            string.Empty,
            string.Empty
        );
        string worldbookJson = JsonSerializer.Serialize(worldbook, JsonOptions);
        string eventsJson = JsonSerializer.Serialize(events, JsonOptions);
        string stateJson = JsonSerializer.Serialize(state, JsonOptions);
        var snapshot = new RoleplaySnapshotRecord
        {
            SnapshotId = RoleplaySnapshotCodec.NewSnapshotId(),
            SessionId = sessionId,
            TurnId = baselineTurnId,
            SnapshotSeq = 0,
            Kind = "baseline",
            SourceSnapshotId = null,
            WorldbookJson = worldbookJson,
            EventsJson = eventsJson,
            StateJson = stateJson,
            ActiveCardId = activeCardId,
            CardLocked = cardLocked,
            SetupComplete = setupComplete,
            ProviderId = string.Empty,
            ModelId = string.Empty,
            SchemaVersion = RoleplaySnapshotCodec.CurrentSchemaVersion,
            CreatedUtc = utc,
        };
        snapshot = snapshot with
        {
            ContentHash = RoleplaySnapshotCodec.ComputeContentHash(snapshot)
        };

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO turn_snapshot(snapshot_id, session_id, turn_id, snapshot_seq, kind,"
            + " source_snapshot_id, content_hash, worldbook_json, events_json, state_json,"
            + " active_card_id, card_locked, setup_complete, provider_id, model_id,"
            + " schema_version, created_utc) VALUES($id, $sid, $tid, 0, 'baseline', NULL, $hash,"
            + " $wb, $ev, $state, $card, $locked, $setup, $provider, $model, 1, $utc);";
        cmd.Parameters.AddWithValue("$id", snapshot.SnapshotId);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", baselineTurnId);
        cmd.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        cmd.Parameters.AddWithValue("$wb", worldbookJson);
        cmd.Parameters.AddWithValue("$ev", eventsJson);
        cmd.Parameters.AddWithValue("$state", stateJson);
        cmd.Parameters.AddWithValue("$card", (object?)activeCardId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$locked", cardLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$setup", setupComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$provider", string.Empty);
        cmd.Parameters.AddWithValue("$model", string.Empty);
        cmd.Parameters.AddWithValue("$utc", utc);
        cmd.ExecuteNonQuery();

        using var updateConfig = conn.CreateCommand();
        updateConfig.Transaction = tx;
        updateConfig.CommandText =
            "UPDATE session_config SET state_json=$state, worldbook_order_json=$order WHERE session_id=$sid;";
        updateConfig.Parameters.AddWithValue("$sid", sessionId);
        updateConfig.Parameters.AddWithValue("$state", stateJson);
        updateConfig.Parameters.AddWithValue(
            "$order",
            JsonSerializer.Serialize(worldbook.Select(item => item.EntryId).ToList(), JsonOptions)
        );
        updateConfig.ExecuteNonQuery();
    }

    private static List<BaselineWorldbookItem> ReadWorldbook(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sessionId
    )
    {
        var result = new List<BaselineWorldbookItem>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT entry_id, key, content, enabled, order_no, version, source, card_id, updated_utc"
            + " FROM worldbook WHERE session_id=$sid ORDER BY order_no, key;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(
                new BaselineWorldbookItem(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetInt32(3) != 0,
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)
                )
            );
        }
        return result;
    }

    private static List<BaselineEventItem> ReadEvents(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sessionId
    )
    {
        var result = new List<BaselineEventItem>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT event_id, happened_utc, seq, summary, tag, source, origin_turn_id, origin_call_id"
            + " FROM events WHERE session_id=$sid ORDER BY seq;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(
                new BaselineEventItem(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)
                )
            );
        }
        return result;
    }

    private static string? ReadCardFingerprint(
        SqliteConnection conn,
        SqliteTransaction tx,
        string? cardId
    )
    {
        if (string.IsNullOrWhiteSpace(cardId))
        {
            return null;
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT name, description, personality, scenario, first_message, example_dialogue,"
            + " source_kind, source_blob_ref FROM cards WHERE card_id=$card;";
        cmd.Parameters.AddWithValue("$card", cardId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }
        return RoleplaySnapshotCodec.ComputeCardFingerprint(
            cardId,
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7)
        );
    }

    private sealed record BaselineWorldbookItem(
        string EntryId,
        string Key,
        string? Content,
        bool Enabled,
        int Order,
        int Version,
        string? Source,
        string? CardId,
        string? UpdatedUtc
    );

    private sealed record BaselineEventItem(
        string EventId,
        string HappenedUtc,
        long Seq,
        string Summary,
        string? Tag,
        string? Source,
        string? OriginTurnId,
        string? OriginCallId
    );

    private sealed record BaselineState(
        List<BaselineWorldbookItem> Worldbook,
        List<BaselineEventItem> Events,
        bool SetupComplete,
        bool CardLocked,
        string? ActiveCardId,
        string? CardFingerprint,
        string? SourceSessionId,
        string? SourceTurnId,
        string? ProviderId,
        string? ModelId
    );
}
