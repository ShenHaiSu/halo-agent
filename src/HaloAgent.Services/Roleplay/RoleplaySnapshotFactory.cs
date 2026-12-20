using System.Text.Json;
using System.Text.Json.Nodes;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Roleplay;

/// <summary>快照锚点定位、显式恢复工厂与角色扮演会话硬删除。</summary>
public sealed class RoleplaySnapshotFactory
{
    private const string BranchMarker = ":branch:";
    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, };

    private readonly RoleplayStorageRoot _root;
    private readonly RoleplayStorageLocator _locator;

    public RoleplaySnapshotFactory(RoleplayStorageRoot root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _locator = new RoleplayStorageLocator(root);
    }

    public RoleplaySnapshotFactory(IStoragePathProvider storage)
        : this(new RoleplayStorageRoot(storage)) { }

    /// <summary>按消息所属回合选择 turn_end；未完成回合回退，最终才取 seq=0 基线。</summary>
    public async Task<RoleplaySnapshotAnchorResult> ResolveAnchorAsync(
        string sessionId,
        string anchorMessageId,
        CancellationToken ct = default
    )
    {
        RoleplayStorageResolution resolution = await _locator
            .ResolveAsync(sessionId, ct)
            .ConfigureAwait(false);
        if (!resolution.Success || resolution.Storage == null)
        {
            return RoleplaySnapshotAnchorResult.Fail(
                resolution.ErrorCode ?? HaloErrorCodes.RoleplayBranchUnconfigured,
                resolution.ErrorMessage ?? "角色扮演存储未配置"
            );
        }
        return await ResolveAnchorCoreAsync(resolution.Storage, sessionId, anchorMessageId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>桥入口使用的一次性 createFromBranch 工厂。</summary>
    public async Task<RoleplaySnapshotOperationResult> CreateFromBranchAsync(
        BranchSpaceSessionRequest request,
        CancellationToken ct = default
    )
    {
        if (
            request == null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.AnchorMessageId)
        )
        {
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "分支请求缺少会话或锚点消息"
            );
        }

        RoleplaySnapshotAnchorResult anchor = await ResolveAnchorAsync(
                request.SessionId,
                request.AnchorMessageId,
                ct
            )
            .ConfigureAwait(false);
        if (!anchor.Success || anchor.Snapshot == null || anchor.SpaceInstanceId == null)
        {
            return RoleplaySnapshotOperationResult.Fail(
                anchor.ErrorCode ?? HaloErrorCodes.RoleplayBranchNoSnapshot,
                anchor.ErrorMessage ?? "没有可用快照"
            );
        }

        var storage = new RoleplayStorage(_root, anchor.SpaceInstanceId);
        SnapshotValidationResult? validation = await ValidateForRestoreAsync(
                storage,
                request.SessionId,
                anchor.Snapshot,
                ct
            )
            .ConfigureAwait(false);
        if (validation != null)
        {
            await WriteRestoreAuditAsync(
                    storage,
                    request.SessionId,
                    anchor.Snapshot.SnapshotId,
                    "rejected",
                    validation.ErrorMessage,
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                validation.ErrorCode,
                validation.ErrorMessage
            );
        }

        return await RestoreCoreAsync(
                storage,
                request.SessionId,
                request.AnchorMessageId,
                anchor.Snapshot,
                request.Title,
                anchor.SnapshotCount,
                ct
            )
            .ConfigureAwait(false);
    }

    /// <summary>显式 restoreFromSnapshot 工厂；新 session_id 和完整配置由服务端一次性生成。</summary>
    public async Task<RoleplaySnapshotOperationResult> RestoreFromSnapshotAsync(
        RoleplaySnapshotRestoreRequest request,
        CancellationToken ct = default
    )
    {
        if (
            request == null
            || string.IsNullOrWhiteSpace(request.SessionId)
            || string.IsNullOrWhiteSpace(request.SnapshotId)
        )
        {
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.RoleplayBranchNoSnapshot,
                "恢复请求缺少会话或快照标识"
            );
        }

        RoleplayStorage? storage;
        if (!string.IsNullOrWhiteSpace(request.SpaceInstanceId))
        {
            if (!IsSafeSpaceInstanceId(request.SpaceInstanceId))
            {
                return RoleplaySnapshotOperationResult.Fail(
                    HaloErrorCodes.RoleplayBranchUnconfigured,
                    "角色扮演空间标识无效"
                );
            }
            try
            {
                storage = new RoleplayStorage(_root, request.SpaceInstanceId);
            }
            catch
            {
                return RoleplaySnapshotOperationResult.Fail(
                    HaloErrorCodes.RoleplayBranchUnconfigured,
                    "角色扮演空间标识无效"
                );
            }
        }
        else
        {
            RoleplayStorageResolution resolution = await _locator
                .ResolveAsync(request.SessionId, ct)
                .ConfigureAwait(false);
            if (!resolution.Success || resolution.Storage == null)
            {
                return RoleplaySnapshotOperationResult.Fail(
                    resolution.ErrorCode ?? HaloErrorCodes.RoleplayBranchUnconfigured,
                    resolution.ErrorMessage ?? "角色扮演存储未配置"
                );
            }
            storage = resolution.Storage;
        }

        RoleplaySnapshotRecord? snapshot;
        using (SqliteConnection conn = storage.OpenConnection())
        {
            snapshot = ReadSnapshotById(conn, request.SessionId, request.SnapshotId);
        }
        if (snapshot == null)
        {
            await WriteRestoreAuditAsync(
                    storage,
                    request.SessionId,
                    request.SnapshotId,
                    "rejected",
                    "指定快照不存在",
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.RoleplayBranchNoSnapshot,
                "指定快照不存在"
            );
        }
        if (!await IsSnapshotTurnRestorableAsync(storage, snapshot, ct).ConfigureAwait(false))
        {
            await WriteRestoreAuditAsync(
                    storage,
                    request.SessionId,
                    snapshot.SnapshotId,
                    "rejected",
                    "锚点回合未完成，不能直接恢复该快照",
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.RoleplayBranchNoSnapshot,
                "锚点回合未完成，请回退最近已完成回合"
            );
        }
        if (!await IsConfiguredAsync(storage, request.SessionId, ct).ConfigureAwait(false))
        {
            await WriteRestoreAuditAsync(
                    storage,
                    request.SessionId,
                    request.SnapshotId,
                    "rejected",
                    "源会话尚未完成配置",
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "源会话尚未完成配置"
            );
        }

        SnapshotValidationResult? validation = await ValidateForRestoreAsync(
                storage,
                request.SessionId,
                snapshot,
                ct
            )
            .ConfigureAwait(false);
        if (validation != null)
        {
            await WriteRestoreAuditAsync(
                    storage,
                    request.SessionId,
                    snapshot.SnapshotId,
                    "rejected",
                    validation.ErrorMessage,
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                validation.ErrorCode,
                validation.ErrorMessage
            );
        }

        int count = CountSnapshots(storage, request.SessionId);
        return await RestoreCoreAsync(
                storage,
                request.SessionId,
                request.AnchorMessageId,
                snapshot,
                request.Title,
                count,
                ct
            )
            .ConfigureAwait(false);
    }

    /// <summary>硬删除源会话，并清空跨分支的 provenance；不删除共享 cards 行。</summary>
    public async Task<bool> DeleteSessionAsync(
        string spaceInstanceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        if (
            !IsSafeSpaceInstanceId(spaceInstanceId)
            || string.IsNullOrWhiteSpace(sessionId)
            || sessionId.Length > 256
            || sessionId.IndexOf('\0') >= 0
        )
        {
            return false;
        }
        var storage = new RoleplayStorage(_root, spaceInstanceId);
        storage.EnsureDatabase();
        HashSet<string> sourceSnapshotIds;
        using (SqliteConnection conn = storage.OpenConnection())
        using (SqliteTransaction tx = conn.BeginTransaction())
        {
            sourceSnapshotIds = ReadSnapshotIds(conn, tx, sessionId);
            foreach (
                string table in new[]
                {
                    "blocks",
                    "messages",
                    "turns",
                    "worldbook_change_log",
                    "worldbook",
                    "events",
                    "turn_snapshot",
                    "session_config",
                    "sessions",
                }
            )
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"DELETE FROM {table} WHERE session_id=$sid;";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        foreach (RoleplayStorage candidate in _locator.EnumerateStorages())
        {
            ct.ThrowIfCancellationRequested();
            await ClearProvenanceAsync(candidate, sessionId, sourceSnapshotIds, ct)
                .ConfigureAwait(false);
        }
        return true;
    }

    private async Task<RoleplaySnapshotAnchorResult> ResolveAnchorCoreAsync(
        RoleplayStorage storage,
        string sessionId,
        string anchorMessageId,
        CancellationToken ct
    )
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(anchorMessageId) || anchorMessageId.Length > 512)
        {
            return RoleplaySnapshotAnchorResult.Fail(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "锚点消息标识无效"
            );
        }

        using SqliteConnection conn = storage.OpenConnection();
        if (!await IsConfiguredAsync(storage, sessionId, ct).ConfigureAwait(false))
        {
            return RoleplaySnapshotAnchorResult.Fail(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "源会话尚未完成配置"
            );
        }
        int snapshotCount = CountSnapshots(storage, sessionId);
        TurnInfo? anchorTurn = FindAnchorTurn(conn, sessionId, anchorMessageId);
        string? turnId = anchorTurn?.TurnId;
        if (turnId == null && anchorMessageId.StartsWith("uturn-", StringComparison.Ordinal))
        {
            turnId = anchorMessageId;
        }

        RoleplaySnapshotRecord? exact = null;
        if (turnId != null)
        {
            exact = ReadSnapshotByTurn(conn, sessionId, turnId);
            if (exact == null && !string.IsNullOrWhiteSpace(anchorTurn?.RequestId))
            {
                exact = ReadSnapshotByTurn(conn, sessionId, anchorTurn!.RequestId!);
            }
        }
        if (exact == null && turnId == null)
        {
            exact = ReadSnapshotByTurn(conn, sessionId, anchorMessageId);
            turnId = exact?.TurnId;
        }

        bool completed =
            anchorTurn == null
            || string.IsNullOrWhiteSpace(anchorTurn.Status)
            || string.Equals(anchorTurn.Status, "completed", StringComparison.OrdinalIgnoreCase);
        if (exact != null && completed)
        {
            return RoleplaySnapshotAnchorResult.Ok(
                storage.SpaceInstanceId,
                exact,
                turnId ?? exact.TurnId,
                snapshotCount
            );
        }

        List<SnapshotCandidate> candidates = ReadTurnEndCandidates(conn, sessionId);
        SnapshotCandidate? selected = null;
        if (anchorTurn?.TurnSeq != null)
        {
            selected = candidates
                .Where(c => c.TurnSeq.HasValue && c.TurnSeq.Value < anchorTurn.TurnSeq.Value)
                .OrderByDescending(c => c.TurnSeq)
                .ThenByDescending(c => c.Snapshot.SnapshotSeq)
                .FirstOrDefault();
            if (selected == null && exact != null)
            {
                selected = candidates
                    .Where(c => c.Snapshot.SnapshotSeq < exact.SnapshotSeq)
                    .OrderByDescending(c => c.Snapshot.SnapshotSeq)
                    .FirstOrDefault();
            }
        }
        else if (anchorTurn == null || anchorTurn.TurnSeq == null)
        {
            selected = candidates.FirstOrDefault();
        }
        if (selected != null)
        {
            return RoleplaySnapshotAnchorResult.Ok(
                storage.SpaceInstanceId,
                selected.Snapshot,
                selected.Snapshot.TurnId,
                snapshotCount
            );
        }

        RoleplaySnapshotRecord? baseline = ReadBaseline(conn, sessionId);
        if (baseline != null)
        {
            return RoleplaySnapshotAnchorResult.Ok(
                storage.SpaceInstanceId,
                baseline,
                baseline.TurnId,
                snapshotCount
            );
        }
        return RoleplaySnapshotAnchorResult.Fail(
            HaloErrorCodes.RoleplayBranchNoSnapshot,
            "该会话 truly 没有可用快照"
        );
    }

    private static async Task<bool> IsSnapshotTurnRestorableAsync(
        RoleplayStorage storage,
        RoleplaySnapshotRecord snapshot,
        CancellationToken ct
    )
    {
        if (!string.Equals(snapshot.Kind, "turn_end", StringComparison.Ordinal))
        {
            return true;
        }
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status FROM turns WHERE session_id=$sid AND turn_id=$tid;";
        cmd.Parameters.AddWithValue("$sid", snapshot.SessionId);
        cmd.Parameters.AddWithValue("$tid", snapshot.TurnId);
        object? value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (value == null || value == DBNull.Value)
        {
            return true;
        }
        return string.Equals(
            Convert.ToString(value),
            "completed",
            StringComparison.OrdinalIgnoreCase
        );
    }

    private static async Task<bool> IsConfiguredAsync(
        RoleplayStorage storage,
        string sessionId,
        CancellationToken ct
    )
    {
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT setup_complete FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        object? value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value != null && value != DBNull.Value && Convert.ToInt32(value) == 1;
    }

    private static async Task<SnapshotValidationResult?> ValidateForRestoreAsync(
        RoleplayStorage storage,
        string sessionId,
        RoleplaySnapshotRecord snapshot,
        CancellationToken ct
    )
    {
        if (
            !RoleplaySnapshotValidator.TryValidate(
                snapshot,
                sessionId,
                out RoleplaySnapshotState? state,
                out string? error
            )
        )
        {
            return new SnapshotValidationResult(HaloErrorCodes.ValidationFailed, error ?? "快照校验失败");
        }
        if (
            state == null
            || !snapshot.SetupComplete
            || string.IsNullOrWhiteSpace(snapshot.ActiveCardId)
        )
        {
            return new SnapshotValidationResult(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "源会话配置不完整"
            );
        }
        if (string.IsNullOrWhiteSpace(state.CardFingerprint))
        {
            return new SnapshotValidationResult(
                HaloErrorCodes.ValidationFailed,
                "快照缺少角色卡 fingerprint"
            );
        }

        using SqliteConnection conn = storage.OpenConnection();
        if (!ValidateSnapshotSequence(conn, sessionId, out string? sequenceError))
        {
            return new SnapshotValidationResult(
                HaloErrorCodes.ValidationFailed,
                sequenceError ?? "快照 seq 不单调"
            );
        }
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT name, description, personality, scenario, first_message, example_dialogue,"
            + " source_kind, source_blob_ref FROM cards WHERE card_id=$card;";
        cmd.Parameters.AddWithValue("$card", snapshot.ActiveCardId);
        using SqliteDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return new SnapshotValidationResult(
                HaloErrorCodes.RoleplayBranchUnconfigured,
                "快照引用的角色卡不存在"
            );
        }
        string fingerprint = RoleplaySnapshotCodec.ComputeCardFingerprint(
            snapshot.ActiveCardId,
            ReadNullableString(reader, 0),
            ReadNullableString(reader, 1),
            ReadNullableString(reader, 2),
            ReadNullableString(reader, 3),
            ReadNullableString(reader, 4),
            ReadNullableString(reader, 5),
            ReadNullableString(reader, 6),
            ReadNullableString(reader, 7)
        );
        return string.Equals(fingerprint, state.CardFingerprint, StringComparison.OrdinalIgnoreCase)
            ? null
            : new SnapshotValidationResult(
                HaloErrorCodes.ValidationFailed,
                "角色卡 fingerprint 与快照不一致"
            );
    }

    private static bool ValidateSnapshotSequence(
        SqliteConnection conn,
        string sessionId,
        out string? error
    )
    {
        error = null;
        long previousTurnEnd = 0;
        int baselineCount = 0;
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT snapshot_seq, kind FROM turn_snapshot WHERE session_id=$sid ORDER BY snapshot_seq;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            long sequence = reader.GetInt64(0);
            string kind = reader.GetString(1);
            if (
                sequence < 0
                || (kind == "turn_end" && sequence < 1)
                || (kind != "turn_end" && sequence != 0)
            )
            {
                error = "快照 seq 与 kind 不一致";
                return false;
            }
            if (sequence == 0)
            {
                baselineCount++;
            }
            else
            {
                if (sequence <= previousTurnEnd)
                {
                    error = "turn_end snapshot_seq 必须严格递增";
                    return false;
                }
                previousTurnEnd = sequence;
            }
        }
        if (baselineCount > 1)
        {
            error = "会话存在多个 seq=0 基线";
            return false;
        }
        return true;
    }

    private async Task<RoleplaySnapshotOperationResult> RestoreCoreAsync(
        RoleplayStorage storage,
        string sourceSessionId,
        string? anchorMessageId,
        RoleplaySnapshotRecord anchor,
        string? requestedTitle,
        int snapshotCount,
        CancellationToken ct
    )
    {
        if (
            !RoleplaySnapshotValidator.TryValidate(
                anchor,
                sourceSessionId,
                out RoleplaySnapshotState? state,
                out string? error
            )
        )
        {
            await WriteRestoreAuditAsync(
                    storage,
                    sourceSessionId,
                    anchor.SnapshotId,
                    "rejected",
                    error ?? "快照校验失败",
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.ValidationFailed,
                error ?? "快照校验失败"
            );
        }
        if (state == null)
        {
            return RoleplaySnapshotOperationResult.Fail(HaloErrorCodes.ValidationFailed, "快照状态为空");
        }

        string newSessionId = RoleplaySnapshotCodec.NewSessionId();
        string newSnapshotId = RoleplaySnapshotCodec.NewSnapshotId();
        string branchTurnId = anchor.TurnId + BranchMarker + newSessionId;
        string marker = BranchMarker + newSessionId;
        int priorDepth = CountOccurrences(anchor.TurnId, BranchMarker);
        string inheritedTitle =
            ReadBranchTitle(storage, sourceSessionId)
            ?? "branch" + string.Concat(Enumerable.Repeat(BranchMarker, priorDepth));
        string title =
            (string.IsNullOrWhiteSpace(requestedTitle) ? inheritedTitle : requestedTitle!.Trim())
            + marker;
        int branchDepth = CountOccurrences(title, BranchMarker);
        if (title.Length > 200 || RoleplayToolArgumentGuard.ContainsInjectionMarker(title))
        {
            return RoleplaySnapshotOperationResult.Fail(HaloErrorCodes.ValidationFailed, "分支标题无效");
        }
        string utc = DateTime.UtcNow.ToString("o");

        var worldbookIds = state.Worldbook.ToDictionary(
            item => item.EntryId,
            _ => "wb_" + Guid.NewGuid().ToString("N"),
            StringComparer.Ordinal
        );
        var eventIds = new Dictionary<int, string>();
        var worldbook = new List<RoleplaySnapshotWorldbookItem>(state.Worldbook.Count);
        foreach (RoleplaySnapshotWorldbookItem item in state.Worldbook)
        {
            worldbook.Add(item with { EntryId = worldbookIds[item.EntryId] });
        }
        var events = new List<RoleplaySnapshotEventItem>(state.Events.Count);
        for (int i = 0; i < state.Events.Count; i++)
        {
            RoleplaySnapshotEventItem item = state.Events[i];
            string eventId = "evt_" + Guid.NewGuid().ToString("N");
            eventIds[i] = eventId;
            events.Add(item with { EventId = eventId });
        }
        var restoredState = state with
        {
            Worldbook = worldbook,
            Events = events,
            SetupComplete = true,
            CardLocked = anchor.CardLocked,
            ActiveCardId = anchor.ActiveCardId,
            SourceSessionId = sourceSessionId,
            SourceTurnId = anchor.TurnId,
            ProviderId = anchor.ProviderId,
            ModelId = anchor.ModelId,
        };
        string worldbookJson = JsonSerializer.Serialize(worldbook, JsonOptions);
        string eventsJson = JsonSerializer.Serialize(events, JsonOptions);
        string stateJson = JsonSerializer.Serialize(restoredState, JsonOptions);
        string branchSourceJson = JsonSerializer.Serialize(
            new
            {
                sourceSessionId,
                anchorMessageId,
                anchorSnapshotId = anchor.SnapshotId,
                anchorTurnId = anchor.TurnId,
                frozenAtUtc = anchor.CreatedUtc,
                snapshotCount,
                marker,
                title,
                sourceSessionTitle = inheritedTitle,
                branchDepth,
            },
            JsonOptions
        );
        var branchSnapshot = new RoleplaySnapshotRecord
        {
            SnapshotId = newSnapshotId,
            SessionId = newSessionId,
            TurnId = branchTurnId,
            SnapshotSeq = 0,
            Kind = "branch_baseline",
            SourceSnapshotId = anchor.SnapshotId,
            WorldbookJson = worldbookJson,
            EventsJson = eventsJson,
            StateJson = stateJson,
            ActiveCardId = anchor.ActiveCardId,
            CardLocked = anchor.CardLocked,
            SetupComplete = true,
            ProviderId = anchor.ProviderId,
            ModelId = anchor.ModelId,
            SchemaVersion = RoleplaySnapshotCodec.CurrentSchemaVersion,
            CreatedUtc = utc,
        };
        branchSnapshot = branchSnapshot with
        {
            ContentHash = RoleplaySnapshotCodec.ComputeContentHash(branchSnapshot),
        };

        try
        {
            storage.EnsureDatabase();
            using SqliteConnection conn = storage.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            try
            {
                ct.ThrowIfCancellationRequested();
                using (var session = conn.CreateCommand())
                {
                    session.Transaction = tx;
                    session.CommandText =
                        "INSERT INTO sessions(session_id, storage_format, session_kind, created_utc)"
                        + " VALUES($sid, 1, 'main', $utc);";
                    session.Parameters.AddWithValue("$sid", newSessionId);
                    session.Parameters.AddWithValue("$utc", utc);
                    session.ExecuteNonQuery();
                }
                using (var config = conn.CreateCommand())
                {
                    config.Transaction = tx;
                    config.CommandText =
                        "INSERT INTO session_config(session_id, setup_complete, active_card_id, card_locked,"
                        + " state_json, worldbook_order_json, card_display_name, card_avatar_ref,"
                        + " card_tags_json, card_note, branch_anchor_snapshot_id, branch_source_json, updated_utc)"
                        + " VALUES($sid, 1, $card, $locked, $state, $order, NULL, NULL, NULL, NULL,"
                        + " $anchor, $source, $utc);";
                    config.Parameters.AddWithValue("$sid", newSessionId);
                    config.Parameters.AddWithValue(
                        "$card",
                        (object?)anchor.ActiveCardId ?? DBNull.Value
                    );
                    config.Parameters.AddWithValue("$locked", anchor.CardLocked ? 1 : 0);
                    config.Parameters.AddWithValue("$state", stateJson);
                    config.Parameters.AddWithValue(
                        "$order",
                        JsonSerializer.Serialize(
                            worldbook.Select(item => item.EntryId).ToList(),
                            JsonOptions
                        )
                    );
                    config.Parameters.AddWithValue("$anchor", anchor.SnapshotId);
                    config.Parameters.AddWithValue("$source", branchSourceJson);
                    config.Parameters.AddWithValue("$utc", utc);
                    config.ExecuteNonQuery();
                }
                foreach (RoleplaySnapshotWorldbookItem item in worldbook)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO worldbook(entry_id, session_id, source, card_id, key, content,"
                        + " order_no, enabled, version, updated_utc) VALUES($eid, $sid, $source, $card,"
                        + " $key, $content, $order, $enabled, $version, $utc);";
                    cmd.Parameters.AddWithValue("$eid", item.EntryId);
                    cmd.Parameters.AddWithValue("$sid", newSessionId);
                    cmd.Parameters.AddWithValue("$source", (object?)item.Source ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$card", (object?)item.CardId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$key", item.Key);
                    cmd.Parameters.AddWithValue("$content", (object?)item.Content ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$order", item.Order);
                    cmd.Parameters.AddWithValue("$enabled", item.Enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("$version", item.Version);
                    cmd.Parameters.AddWithValue("$utc", item.UpdatedUtc ?? utc);
                    cmd.ExecuteNonQuery();
                }
                for (int i = 0; i < events.Count; i++)
                {
                    RoleplaySnapshotEventItem item = events[i];
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO events(event_id, session_id, happened_utc, summary, tag, seq, source,"
                        + " origin_turn_id, origin_call_id) VALUES($eid, $sid, $utc, $summary, $tag, $seq,"
                        + " $source, $turn, $call);";
                    cmd.Parameters.AddWithValue("$eid", eventIds[i]);
                    cmd.Parameters.AddWithValue("$sid", newSessionId);
                    cmd.Parameters.AddWithValue("$utc", item.HappenedUtc ?? utc);
                    cmd.Parameters.AddWithValue("$summary", item.Summary);
                    cmd.Parameters.AddWithValue("$tag", (object?)item.Tag ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$seq", item.Seq);
                    cmd.Parameters.AddWithValue("$source", (object?)item.Source ?? DBNull.Value);
                    cmd.Parameters.AddWithValue(
                        "$turn",
                        (object?)item.OriginTurnId ?? DBNull.Value
                    );
                    cmd.Parameters.AddWithValue(
                        "$call",
                        (object?)item.OriginCallId ?? DBNull.Value
                    );
                    cmd.ExecuteNonQuery();
                }
                InsertSnapshot(conn, tx, branchSnapshot);
                using (var audit = conn.CreateCommand())
                {
                    audit.Transaction = tx;
                    audit.CommandText =
                        "INSERT INTO worldbook_change_log(change_id, session_id, source, op, target_id,"
                        + " before_json, after_json, origin_turn_id, origin_call_id, changed_utc)"
                        + " VALUES($cid, $sid, 'branch', 'restore', $target, NULL, $after, $turn, NULL, $utc);";
                    audit.Parameters.AddWithValue("$cid", "chg_" + Guid.NewGuid().ToString("N"));
                    audit.Parameters.AddWithValue("$sid", newSessionId);
                    audit.Parameters.AddWithValue("$target", anchor.SnapshotId);
                    audit.Parameters.AddWithValue("$after", branchSourceJson);
                    audit.Parameters.AddWithValue("$turn", (object?)anchor.TurnId ?? DBNull.Value);
                    audit.Parameters.AddWithValue("$utc", utc);
                    audit.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                try
                {
                    tx.Rollback();
                }
                catch
                {
                    // 回滚失败不允许返回部分恢复成功。
                }
                throw;
            }
        }
        catch (Exception ex)
        {
            await WriteRestoreAuditAsync(
                    storage,
                    sourceSessionId,
                    anchor.SnapshotId,
                    "failed",
                    ex.Message,
                    ct
                )
                .ConfigureAwait(false);
            return RoleplaySnapshotOperationResult.Fail(
                HaloErrorCodes.Internal,
                "恢复失败：" + ex.Message
            );
        }

        string? displayName = ReadCardDisplayName(storage, anchor.ActiveCardId);
        return RoleplaySnapshotOperationResult.Ok(
            new SpaceBranchResult
            {
                SessionId = newSessionId,
                SourceSessionId = sourceSessionId,
                AnchorSnapshotId = anchor.SnapshotId,
                AnchorTurnId = anchor.TurnId,
                SnapshotCount = snapshotCount,
                CardDisplayName = displayName,
                WorldbookCount = worldbook.Count,
                EventCount = events.Count,
                FrozenAtUtc = anchor.CreatedUtc,
            }
        );
    }

    private static void InsertSnapshot(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplaySnapshotRecord snapshot
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO turn_snapshot(snapshot_id, session_id, turn_id, snapshot_seq, kind,"
            + " source_snapshot_id, content_hash, worldbook_json, events_json, state_json,"
            + " active_card_id, card_locked, setup_complete, provider_id, model_id, schema_version, created_utc)"
            + " VALUES($id, $sid, $tid, $seq, $kind, $source, $hash, $wb, $ev, $state, $card,"
            + " $locked, $setup, $provider, $model, $schema, $utc);";
        cmd.Parameters.AddWithValue("$id", snapshot.SnapshotId);
        cmd.Parameters.AddWithValue("$sid", snapshot.SessionId);
        cmd.Parameters.AddWithValue("$tid", snapshot.TurnId);
        cmd.Parameters.AddWithValue("$seq", snapshot.SnapshotSeq);
        cmd.Parameters.AddWithValue("$kind", snapshot.Kind);
        cmd.Parameters.AddWithValue("$source", (object?)snapshot.SourceSnapshotId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        cmd.Parameters.AddWithValue("$wb", snapshot.WorldbookJson);
        cmd.Parameters.AddWithValue("$ev", snapshot.EventsJson);
        cmd.Parameters.AddWithValue("$state", snapshot.StateJson);
        cmd.Parameters.AddWithValue("$card", (object?)snapshot.ActiveCardId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$locked", snapshot.CardLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$setup", snapshot.SetupComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$provider", (object?)snapshot.ProviderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)snapshot.ModelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$schema", snapshot.SchemaVersion);
        cmd.Parameters.AddWithValue("$utc", snapshot.CreatedUtc);
        cmd.ExecuteNonQuery();
    }

    private static async Task WriteRestoreAuditAsync(
        RoleplayStorage storage,
        string sessionId,
        string snapshotId,
        string operation,
        string message,
        CancellationToken ct
    )
    {
        try
        {
            storage.EnsureDatabase();
            using SqliteConnection conn = storage.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO worldbook_change_log(change_id, session_id, source, op, target_id,"
                + " before_json, after_json, origin_turn_id, origin_call_id, changed_utc)"
                + " VALUES($cid, $sid, 'branch_restore', $op, $target, NULL, $after, NULL, NULL, $utc);";
            cmd.Parameters.AddWithValue("$cid", "chg_" + Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$op", operation);
            cmd.Parameters.AddWithValue("$target", snapshotId);
            cmd.Parameters.AddWithValue(
                "$after",
                JsonSerializer.Serialize(new { message }, JsonOptions)
            );
            cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // 审计写入失败也不允许回退为部分恢复。
        }
    }

    private static int CountSnapshots(RoleplayStorage storage, string sessionId)
    {
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM turn_snapshot WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string? ReadBranchTitle(RoleplayStorage storage, string sessionId)
    {
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT branch_source_json FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        object? value = cmd.ExecuteScalar();
        if (value == null || value == DBNull.Value)
        {
            return null;
        }
        try
        {
            return JsonNode
                .Parse(Convert.ToString(value) ?? string.Empty)
                ?["title"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int CountOccurrences(string? value, string marker) =>
        string.IsNullOrEmpty(value)
            ? 0
            : value.Split(new[] { marker }, StringSplitOptions.None).Length - 1;

    private static string? ReadCardDisplayName(RoleplayStorage storage, string? cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId))
        {
            return null;
        }
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM cards WHERE card_id=$card;";
        cmd.Parameters.AddWithValue("$card", cardId);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    private static HashSet<string> ReadSnapshotIds(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sessionId
    )
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT snapshot_id FROM turn_snapshot WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    private static async Task ClearProvenanceAsync(
        RoleplayStorage storage,
        string sourceSessionId,
        HashSet<string> sourceSnapshotIds,
        CancellationToken ct
    )
    {
        using SqliteConnection conn = storage.OpenConnection();
        using SqliteTransaction tx = conn.BeginTransaction();
        try
        {
            var snapshots = new List<RoleplaySnapshotRecord>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT * FROM turn_snapshot;";
                using SqliteDataReader reader = await cmd.ExecuteReaderAsync(ct)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    snapshots.Add(ReadSnapshotRecord(reader));
                }
            }
            foreach (RoleplaySnapshotRecord snapshot in snapshots)
            {
                bool sourceReference =
                    snapshot.SourceSnapshotId != null
                    && sourceSnapshotIds.Contains(snapshot.SourceSnapshotId);
                string? stateSource = ReadStateSourceSession(snapshot.StateJson);
                if (
                    !sourceReference
                    && !string.Equals(stateSource, sourceSessionId, StringComparison.Ordinal)
                )
                {
                    continue;
                }
                string newStateJson = ClearStateProvenance(snapshot.StateJson);
                var updated = snapshot with
                {
                    SourceSnapshotId = sourceReference ? null : snapshot.SourceSnapshotId,
                    StateJson = newStateJson,
                };
                updated = updated with
                {
                    ContentHash = RoleplaySnapshotCodec.ComputeContentHash(updated),
                };
                using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText =
                    "UPDATE turn_snapshot SET source_snapshot_id=$source, state_json=$state, content_hash=$hash"
                    + " WHERE snapshot_id=$id;";
                update.Parameters.AddWithValue(
                    "$source",
                    (object?)updated.SourceSnapshotId ?? DBNull.Value
                );
                update.Parameters.AddWithValue("$state", updated.StateJson);
                update.Parameters.AddWithValue("$hash", updated.ContentHash);
                update.Parameters.AddWithValue("$id", updated.SnapshotId);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var configs =
                new List<(string SessionId, string? Anchor, string? Source, string? State)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "SELECT session_id, branch_anchor_snapshot_id, branch_source_json, state_json FROM session_config"
                    + " WHERE branch_anchor_snapshot_id IS NOT NULL OR branch_source_json IS NOT NULL;";
                using SqliteDataReader reader = await cmd.ExecuteReaderAsync(ct)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    configs.Add(
                        (
                            reader.GetString(0),
                            reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2),
                            reader.IsDBNull(3) ? null : reader.GetString(3)
                        )
                    );
                }
            }
            foreach ((string sessionId, string? anchor, string? source, string? state) in configs)
            {
                bool matches = anchor != null && sourceSnapshotIds.Contains(anchor);
                if (!matches && source != null)
                {
                    try
                    {
                        JsonNode? node = JsonNode.Parse(source);
                        matches = string.Equals(
                            node?["sourceSessionId"]?.GetValue<string>(),
                            sourceSessionId,
                            StringComparison.Ordinal
                        );
                    }
                    catch (JsonException)
                    {
                        matches = true;
                    }
                }
                if (!matches)
                {
                    continue;
                }
                string? clearedState = state == null ? null : ClearStateProvenance(state);
                using var update = conn.CreateCommand();
                update.Transaction = tx;
                update.CommandText =
                    "UPDATE session_config SET branch_anchor_snapshot_id=NULL, branch_source_json=NULL,"
                    + " state_json=COALESCE($state, state_json) WHERE session_id=$sid;";
                update.Parameters.AddWithValue("$sid", sessionId);
                update.Parameters.AddWithValue("$state", (object?)clearedState ?? DBNull.Value);
                await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            tx.Commit();
        }
        catch
        {
            try
            {
                tx.Rollback();
            }
            catch
            {
                // provenance 清理失败不影响源会话已硬删除的事实。
            }
            throw;
        }
    }

    private static string ClearStateProvenance(string stateJson)
    {
        JsonNode? node = JsonNode.Parse(stateJson);
        if (node is not JsonObject obj)
        {
            throw new JsonException("state_json 必须是对象");
        }
        obj["sourceSessionId"] = null;
        obj["sourceTurnId"] = null;
        return obj.ToJsonString(JsonOptions);
    }

    private static string? ReadStateSourceSession(string stateJson)
    {
        try
        {
            return JsonNode.Parse(stateJson)?["sourceSessionId"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TurnInfo? FindAnchorTurn(
        SqliteConnection conn,
        string sessionId,
        string anchorMessageId
    )
    {
        string? turnId = null;
        string? role = null;
        string? content = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT role, meta_json, content FROM messages WHERE session_id=$sid AND id=$id;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$id", anchorMessageId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                role = reader.IsDBNull(0) ? null : reader.GetString(0);
                string? meta = reader.IsDBNull(1) ? null : reader.GetString(1);
                content = reader.IsDBNull(2) ? null : reader.GetString(2);
                turnId = ReadTurnIdFromMeta(meta);
                if (
                    turnId == null
                    && string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)
                )
                {
                    turnId = "uturn-" + anchorMessageId;
                }
            }
        }
        TurnInfo? turn = turnId == null ? null : ReadTurn(conn, sessionId, turnId);
        if (turn != null)
        {
            return turn;
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT turn_id, turn_seq, status, last_request_id FROM turns WHERE session_id=$sid"
                + " AND (turn_id=$id OR turn_id=$uturn OR last_request_id=$id) LIMIT 1;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$id", anchorMessageId);
            cmd.Parameters.AddWithValue("$uturn", "uturn-" + anchorMessageId);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return ReadTurnInfo(reader);
            }
        }

        if (turnId != null)
        {
            return new TurnInfo(turnId, null, null, null);
        }
        if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) && content != null)
        {
            var matches = new List<TurnInfo>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT t.turn_id, t.turn_seq, t.status, t.last_request_id FROM turns t"
                    + " JOIN blocks b ON b.session_id=t.session_id AND b.turn_id=t.turn_id"
                    + " AND b.block_id=t.final_block_id WHERE t.session_id=$sid AND b.content=$content"
                    + " ORDER BY t.turn_seq DESC;";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$content", content);
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    matches.Add(ReadTurnInfo(reader));
                }
            }
            return matches.Select(item => item.TurnId).Distinct(StringComparer.Ordinal).Count() == 1
                ? matches[0]
                : null;
        }
        return null;
    }

    private static TurnInfo? ReadTurn(SqliteConnection conn, string sessionId, string turnId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT turn_id, turn_seq, status, last_request_id FROM turns WHERE session_id=$sid AND turn_id=$tid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTurnInfo(reader) : null;
    }

    private static TurnInfo ReadTurnInfo(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            Convert.ToInt64(reader.GetValue(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3)
        );

    private static string? ReadTurnIdFromMeta(string? metaJson)
    {
        if (string.IsNullOrWhiteSpace(metaJson))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(metaJson)?["turnId"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<SnapshotCandidate> ReadTurnEndCandidates(
        SqliteConnection conn,
        string sessionId
    )
    {
        var result = new List<SnapshotCandidate>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT s.*, t.turn_seq FROM turn_snapshot s LEFT JOIN turns t"
            + " ON t.session_id=s.session_id AND t.turn_id=s.turn_id"
            + " WHERE s.session_id=$sid AND s.kind='turn_end'"
            + " AND (t.turn_id IS NULL OR lower(t.status)='completed') ORDER BY s.snapshot_seq DESC;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            RoleplaySnapshotRecord snapshot = ReadSnapshotRecord(reader);
            long? turnSeq = reader.IsDBNull(reader.FieldCount - 1)
                ? null
                : Convert.ToInt64(reader.GetValue(reader.FieldCount - 1));
            result.Add(new SnapshotCandidate(snapshot, turnSeq));
        }
        return result;
    }

    private static RoleplaySnapshotRecord? ReadSnapshotByTurn(
        SqliteConnection conn,
        string sessionId,
        string turnId
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM turn_snapshot WHERE session_id=$sid AND turn_id=$tid AND kind='turn_end' LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSnapshotRecord(reader) : null;
    }

    private static RoleplaySnapshotRecord? ReadSnapshotById(
        SqliteConnection conn,
        string sessionId,
        string snapshotId
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM turn_snapshot WHERE session_id=$sid AND snapshot_id=$id LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$id", snapshotId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSnapshotRecord(reader) : null;
    }

    private static RoleplaySnapshotRecord? ReadBaseline(SqliteConnection conn, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT * FROM turn_snapshot WHERE session_id=$sid AND snapshot_seq=0"
            + " AND kind IN ('baseline','branch_baseline') ORDER BY created_utc DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSnapshotRecord(reader) : null;
    }

    private static RoleplaySnapshotRecord ReadSnapshotRecord(SqliteDataReader reader)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }
        return new RoleplaySnapshotRecord
        {
            SnapshotId = Convert.ToString(values["snapshot_id"]) ?? string.Empty,
            SessionId = Convert.ToString(values["session_id"]) ?? string.Empty,
            TurnId = Convert.ToString(values["turn_id"]) ?? string.Empty,
            SnapshotSeq = Convert.ToInt64(values["snapshot_seq"]),
            Kind = Convert.ToString(values["kind"]) ?? string.Empty,
            SourceSnapshotId = NullableValueString(values["source_snapshot_id"]),
            ContentHash = Convert.ToString(values["content_hash"]),
            WorldbookJson = Convert.ToString(values["worldbook_json"]) ?? "[]",
            EventsJson = Convert.ToString(values["events_json"]) ?? "[]",
            StateJson = Convert.ToString(values["state_json"]) ?? "{}",
            ActiveCardId = NullableValueString(values["active_card_id"]),
            CardLocked = Convert.ToInt32(values["card_locked"]) != 0,
            SetupComplete = Convert.ToInt32(values["setup_complete"]) != 0,
            ProviderId = NullableValueString(values["provider_id"]),
            ModelId = NullableValueString(values["model_id"]),
            SchemaVersion = Convert.ToInt32(values["schema_version"]),
            CreatedUtc = Convert.ToString(values["created_utc"]) ?? string.Empty,
        };
    }

    private static string? ReadNullableString(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    private static string? NullableValueString(object? value) =>
        value == null || value == DBNull.Value ? null : Convert.ToString(value);

    private static bool IsSafeSpaceInstanceId(string? value)
    {
        if (!RoleplayWorkspaceScope.IsWorkspaceId(value) || value!.Length > 128)
        {
            return false;
        }
        foreach (char character in value)
        {
            if (!char.IsLetterOrDigit(character) && character != '_' && character != '-')
            {
                return false;
            }
        }
        return true;
    }

    private sealed record SnapshotValidationResult(string ErrorCode, string ErrorMessage);

    private sealed record TurnInfo(string TurnId, long? TurnSeq, string? Status, string? RequestId);

    private sealed record SnapshotCandidate(RoleplaySnapshotRecord Snapshot, long? TurnSeq);
}
