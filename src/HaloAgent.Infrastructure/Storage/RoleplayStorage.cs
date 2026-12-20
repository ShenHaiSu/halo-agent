using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>
/// 角色扮演读写门面：所有 roleplay 库访问只经此类型，构造期锁定空间实例身份，
/// 非 roleplay 前缀的实例 id 立即拒绝，避免误写工作区库。
/// </summary>
public sealed class RoleplayStorage : ISpaceStore
{
    private readonly RoleplayStorageRoot _root;

    public RoleplayStorage(RoleplayStorageRoot root, string spaceInstanceId)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        SpaceInstanceId = RoleplayWorkspaceScope.EnsureWorkspaceId(spaceInstanceId);
    }

    public string SpaceInstanceId { get; }

    public string DbPath => _root.GetDbPath(SpaceInstanceId);

    public string EnsureDatabase() => _root.EnsureDatabase(SpaceInstanceId);

    public SqliteConnection OpenConnection() => _root.OpenConnection(SpaceInstanceId);

    // ---- 卡锁定与字段写：门面只做原子 SQL 与行数返回，错误码映射交给服务层 ----

    /// <summary>ready 阶段幂等初始化会话配置行；已存在则不动，绝不覆盖锁定态。</summary>
    public async Task<int> EnsureSessionConfigAsync(
        string sessionId,
        string? activeCardId,
        bool setupComplete,
        CancellationToken ct = default
    )
    {
        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO session_config(session_id, setup_complete, active_card_id, card_locked, updated_utc)"
            + " VALUES($sid, $setup, $card, 0, $utc)"
            + " ON CONFLICT(session_id) DO NOTHING;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$setup", setupComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$card", (object?)activeCardId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 首条消息原子锁卡：仅 card_locked=0 时置 1。返回受影响行数，0 表示已锁或配置行不存在；
    /// 判定与写在同一条原子 UPDATE 内完成，杜绝先读后写。
    /// </summary>
    public async Task<int> TryLockCardAsync(
        string sessionId,
        string? turnId,
        string? activeCardId,
        CancellationToken ct = default
    )
    {
        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE session_config SET card_locked=1, updated_utc=$utc"
            + " WHERE session_id=$sid AND card_locked=0;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 换卡 / 改 active_card_id：仅未锁时原子条件更新，0 行表示已锁（或配置行不存在）。
    /// </summary>
    public async Task<int> TryChangeActiveCardAsync(
        string sessionId,
        string newActiveCardId,
        CancellationToken ct = default
    )
    {
        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE session_config SET active_card_id=$card, updated_utc=$utc"
            + " WHERE session_id=$sid AND card_locked=0;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$card", newActiveCardId);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读锁定态：null 表示配置行不存在，否则 0=未锁 / 1=已锁。</summary>
    public async Task<int?> ReadCardLockedAsync(string sessionId, CancellationToken ct = default)
    {
        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT card_locked FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        object? value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value == null || value == DBNull.Value ? null : Convert.ToInt32(value);
    }

    /// <summary>读 active_card_id：配置行不存在或字段为空时返回 null。</summary>
    public async Task<string?> ReadActiveCardIdAsync(
        string sessionId,
        CancellationToken ct = default
    )
    {
        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT active_card_id FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        object? value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value == null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    /// <summary>
    /// 人格字段写：仅未锁时更新共享 cards 行（ready 阶段可配置），已锁时原子 0 行、绝不改卡基线。
    /// </summary>
    public async Task<int> WritePersonalityFieldsAsync(
        string sessionId,
        string cardId,
        RoleplayPersonalityFields fields,
        CancellationToken ct = default
    )
    {
        if (fields == null)
        {
            throw new ArgumentNullException(nameof(fields));
        }

        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE cards SET description=$desc, personality=$per, scenario=$scn,"
            + " first_message=$first, example_dialogue=$ex WHERE card_id=$card"
            + " AND NOT EXISTS (SELECT 1 FROM session_config"
            + " WHERE session_id=$sid AND card_locked=1);";
        cmd.Parameters.AddWithValue("$card", cardId);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$desc", (object?)fields.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$per", (object?)fields.Personality ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$scn", (object?)fields.Scenario ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$first", (object?)fields.FirstMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ex", (object?)fields.ExampleDialogue ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 元数据字段写：落 session_config 独立字段，锁定后仍可编辑；不碰 cards 行、不进 prompt。
    /// </summary>
    public async Task<int> WriteCardMetadataAsync(
        string sessionId,
        RoleplayCardMetadata metadata,
        CancellationToken ct = default
    )
    {
        if (metadata == null)
        {
            throw new ArgumentNullException(nameof(metadata));
        }

        EnsureDatabase();
        using SqliteConnection conn = OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE session_config SET card_display_name=$dn, card_avatar_ref=$ar,"
            + " card_tags_json=$tags, card_note=$note, updated_utc=$utc WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$dn", (object?)metadata.CardDisplayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ar", (object?)metadata.CardAvatarRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tags", (object?)metadata.CardTagsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$note", (object?)metadata.CardNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>人格字段集合：锁定后不可变，ready 阶段可写入共享 cards 行。</summary>
public sealed record RoleplayPersonalityFields
{
    public string? Description { get; init; }
    public string? Personality { get; init; }
    public string? Scenario { get; init; }
    public string? FirstMessage { get; init; }
    public string? ExampleDialogue { get; init; }
}

/// <summary>卡元数据集合：落 session_config 独立字段，锁定后仍可编辑，不进 prompt。</summary>
public sealed record RoleplayCardMetadata
{
    public string? CardDisplayName { get; init; }
    public string? CardAvatarRef { get; init; }
    public string? CardTagsJson { get; init; }
    public string? CardNote { get; init; }
}
