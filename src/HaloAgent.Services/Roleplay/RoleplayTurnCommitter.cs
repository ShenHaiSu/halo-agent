using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 回合成功末的原子固化器：在 roleplay 独立库上用单事务完成五步——
/// ① assistant 消息 + blocks + summary；② staging 写入（世界书乐观锁 + 事件幂等 + change_log）；
/// ③ 重算 state_json；④ 仅状态变化回合固化 turn_snapshot；⑤ commit。
/// 任一步失败整事务回滚，零数据落盘、零快照。所有连接只经 RoleplayStorage.OpenConnection()。
/// </summary>
public sealed class RoleplayTurnCommitter
{
    private static readonly HashSet<string> AllowedBlockKinds =
        new(StringComparer.Ordinal) { "reasoning", "text", "tool_call", "tool_result", };

    private readonly RoleplayStorage _storage;
    private readonly RoleplayToolIdentity _identity;

    public RoleplayTurnCommitter(RoleplayStorage storage, RoleplayToolIdentity identity)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    }

    /// <summary>仅 Completed 且非 Truncated 的终态允许提交；其余一律丢弃。</summary>
    public static bool ShouldCommit(string? terminalStatus)
    {
        if (string.IsNullOrWhiteSpace(terminalStatus))
        {
            return false;
        }
        if (terminalStatus.Contains("Truncated", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return string.Equals(
            terminalStatus.Trim(),
            "Completed",
            StringComparison.OrdinalIgnoreCase
        );
    }

    public async Task<RoleplayCommitResult> CommitAsync(
        RoleplayTurnCommitInput input,
        CancellationToken ct = default
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (input == null)
        {
            return RoleplayCommitResult.Fail(HaloErrorCodes.InvalidArgs, "提交输入不可为空");
        }
        if (!string.IsNullOrWhiteSpace(input.TerminalStatus) && !ShouldCommit(input.TerminalStatus))
        {
            bool truncated = input.TerminalStatus.Contains(
                "Truncated",
                StringComparison.OrdinalIgnoreCase
            );
            return RoleplayCommitResult.Fail(
                truncated ? HaloErrorCodes.Truncated : HaloErrorCodes.Cancelled,
                "非 Completed 回合不提交 staging 或快照"
            );
        }

        if (
            !string.Equals(
                _identity.SpaceInstanceId,
                _storage.SpaceInstanceId,
                StringComparison.Ordinal
            )
        )
        {
            return RoleplayCommitResult.Fail(
                HaloErrorCodes.RoleplayCrossSessionWrite,
                "空间实例身份与存储门面不一致"
            );
        }
        if (
            !string.Equals(_identity.SessionId, input.SessionId, StringComparison.Ordinal)
            || !string.Equals(_identity.TurnId, input.TurnId, StringComparison.Ordinal)
        )
        {
            return RoleplayCommitResult.Fail(
                HaloErrorCodes.RoleplayCrossSessionWrite,
                "回合身份与提交输入不一致"
            );
        }

        string? validation = ValidateBeforeCommit(input, out string stagedChecksum);
        if (validation != null)
        {
            return RoleplayCommitResult.Fail(HaloErrorCodes.ValidationFailed, validation);
        }

        try
        {
            _storage.EnsureDatabase();
            string utc = DateTime.UtcNow.ToString("o");
            using SqliteConnection conn = _storage.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            try
            {
                // 取消/截断在提交前检查：一旦命中立即回滚，绝不出现“已落盘却报失败”。
                ct.ThrowIfCancellationRequested();

                // ① assistant 消息 + blocks + summary
                StepOne_WriteAssistantTurn(conn, tx, input, utc);

                // ② staging 写入：世界书 / 事件 / change_log（带本批 checksum 审计指纹）
                StepTwo_ApplyStagedWrites(conn, tx, input, utc, stagedChecksum);

                // ③ 重算 state_json 并写回 session_config
                StatePayload state = StepThree_RecomputeState(conn, tx, input, utc);

                // ④ 仅运行态真正变化的回合固化 turn_snapshot
                string? snapshotId = null;
                if (state.StateChanged)
                {
                    snapshotId = StepFour_FreezeSnapshot(conn, tx, input, state, utc);
                }

                ct.ThrowIfCancellationRequested();

                // ⑤ 单事务提交
                tx.Commit();
                return RoleplayCommitResult.Ok(snapshotId);
            }
            catch (Exception)
            {
                try
                {
                    tx.Rollback();
                }
                catch
                {
                    // 回滚失败不改变 fail-closed 结论
                }
                throw;
            }
        }
        catch (RoleplayDomainException ex)
        {
            return RoleplayCommitResult.Fail(ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return RoleplayCommitResult.Fail(HaloErrorCodes.Cancelled, "提交被取消");
        }
        catch (Exception ex)
        {
            return RoleplayCommitResult.Fail(HaloErrorCodes.Internal, "提交失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 提交前二次校验：字段白名单边界、服务端身份绑定、注入标记扫描、确定性 checksum。
    /// 防跨轮次累积绕过与伪造身份混入提交；checksum 同时作为本批写入的审计指纹。
    /// </summary>
    private string? ValidateBeforeCommit(RoleplayTurnCommitInput input, out string stagedChecksum)
    {
        stagedChecksum = string.Empty;
        var staged = input.StagedWrites;
        foreach (StagedWorldbookWrite write in staged.WorldbookWrites)
        {
            if (write.Key.Length is < 1 or > 64)
            {
                return "世界书 key 长度越界";
            }
            if (write.Content.Length is < 1 or > 2000)
            {
                return "世界书 content 长度越界";
            }
            if (RoleplayToolArgumentGuard.ContainsInjectionMarker(write.Content))
            {
                return "世界书 content 命中注入标记";
            }
            if (
                !string.Equals(write.TurnId, _identity.TurnId, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(write.CallId)
            )
            {
                return "世界书写入身份与当前回合不一致";
            }
        }
        foreach (StagedEventWrite write in staged.EventWrites)
        {
            if (write.Summary.Length is < 1 or > 500)
            {
                return "事件 summary 长度越界";
            }
            if (RoleplayToolArgumentGuard.ContainsInjectionMarker(write.Summary))
            {
                return "事件 summary 命中注入标记";
            }
            if (
                !string.Equals(write.TurnId, _identity.TurnId, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(write.CallId)
            )
            {
                return "事件写入身份与当前回合不一致";
            }
        }
        if (RoleplayToolArgumentGuard.ContainsInjectionMarker(input.AssistantText))
        {
            return "assistant 文本命中注入标记";
        }
        if (
            input.SummaryJson != null
            && RoleplayToolArgumentGuard.ContainsInjectionMarker(input.SummaryJson)
        )
        {
            return "摘要命中注入标记";
        }
        string checksumSource;
        try
        {
            checksumSource = JsonSerializer.Serialize(staged);
        }
        catch (Exception ex)
        {
            return "写入快照序列化失败：" + ex.Message;
        }
        stagedChecksum = RoleplayToolArgumentGuard.ComputeChecksum(checksumSource);
        return null;
    }

    private void StepOne_WriteAssistantTurn(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplayTurnCommitInput input,
        string utc
    )
    {
        string sid = _identity.SessionId;
        string snapshotTurnId = string.IsNullOrWhiteSpace(input.SnapshotTurnId)
            ? input.TurnId
            : input.SnapshotTurnId;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT OR IGNORE INTO sessions(session_id, storage_format, session_kind, created_utc)"
                + " VALUES($sid, 1, 'main', $utc);";
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$utc", utc);
            cmd.ExecuteNonQuery();
        }

        string metaJson = JsonSerializer.Serialize(
            new { turnId = snapshotTurnId, userMessageId = input.UserMessageId },
            JsonOptions
        );
        long nextSeq = ReadMaxMessageSeq(conn, tx, sid);
        if (!string.IsNullOrWhiteSpace(input.UserMessageId))
        {
            InsertMessage(
                conn,
                tx,
                sid,
                ref nextSeq,
                input.UserMessageId,
                "user",
                input.UserText ?? string.Empty,
                null,
                metaJson,
                utc
            );
        }
        InsertMessage(
            conn,
            tx,
            sid,
            ref nextSeq,
            string.IsNullOrWhiteSpace(input.AssistantMessageId)
                ? "msg_" + Guid.NewGuid().ToString("N")
                : input.AssistantMessageId,
            "assistant",
            input.AssistantText ?? string.Empty,
            null,
            metaJson,
            utc
        );

        if (!string.IsNullOrWhiteSpace(input.BlocksJson))
        {
            InsertBlocks(conn, tx, sid, snapshotTurnId, input.BlocksJson);
        }

        if (!string.IsNullOrWhiteSpace(input.SummaryJson))
        {
            InsertMessage(
                conn,
                tx,
                sid,
                ref nextSeq,
                "sum_" + Guid.NewGuid().ToString("N"),
                "assistant",
                input.SummaryJson,
                "summary",
                metaJson,
                utc
            );
        }
        WriteCompletedTurn(conn, tx, input, snapshotTurnId, utc);
    }

    private static void InsertMessage(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sid,
        ref long nextSeq,
        string id,
        string role,
        string content,
        string? kind,
        string metaJson,
        string utc
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR IGNORE INTO messages(session_id, seq, id, role, content, reasoning,"
            + " tool_calls_json, tool_call_id, name, images_json, input_tokens, output_tokens,"
            + " cached_tokens, kind, meta_json, created_utc)"
            + " VALUES($sid, $seq, $id, $role, $content, NULL, NULL, NULL, NULL, NULL,"
            + " NULL, NULL, NULL, $kind, $meta, $utc);";
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$seq", nextSeq + 1);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$role", role);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.Parameters.AddWithValue("$kind", (object?)kind ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$meta", metaJson);
        cmd.Parameters.AddWithValue("$utc", utc);
        if (cmd.ExecuteNonQuery() > 0)
        {
            nextSeq++;
        }
    }

    private void WriteCompletedTurn(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplayTurnCommitInput input,
        string snapshotTurnId,
        string utc
    )
    {
        string sid = _identity.SessionId;
        string userContent = input.UserText ?? string.Empty;
        string userPreview = userContent.Length <= 15 ? userContent : userContent.Substring(0, 15);
        int iteration = Math.Max(1, input.Iteration);
        int blockCount = 0;
        int toolCount = 0;
        int charCount = 0;
        string? finalBlockId = null;
        if (!string.IsNullOrWhiteSpace(input.TurnSummaryJson))
        {
            using JsonDocument doc = JsonDocument.Parse(input.TurnSummaryJson);
            iteration = Math.Max(1, GetInt(doc.RootElement, iteration, "iterEnd", "iter_end"));
            blockCount = GetInt(doc.RootElement, 0, "blocks");
            toolCount = GetInt(doc.RootElement, 0, "tools");
            charCount = GetInt(doc.RootElement, 0, "chars");
            finalBlockId = GetString(doc.RootElement, "finalBlockId", "final_block_id");
        }
        else if (!string.IsNullOrWhiteSpace(input.BlocksJson))
        {
            using JsonDocument blocks = JsonDocument.Parse(input.BlocksJson);
            if (blocks.RootElement.ValueKind == JsonValueKind.Array)
            {
                blockCount = blocks.RootElement.GetArrayLength();
                foreach (JsonElement block in blocks.RootElement.EnumerateArray())
                {
                    if (
                        string.Equals(
                            GetString(block, "kind"),
                            "tool_call",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        toolCount++;
                    }
                    charCount += GetInt(block, 0, "charCount", "char_count");
                    if (string.Equals(GetString(block, "tag"), "final", StringComparison.Ordinal))
                    {
                        finalBlockId = GetString(block, "blockId", "block_id", "id");
                    }
                }
            }
        }

        long turnSeq;
        using (var max = conn.CreateCommand())
        {
            max.Transaction = tx;
            max.CommandText = "SELECT COALESCE(MAX(turn_seq), 0) FROM turns WHERE session_id=$sid;";
            max.Parameters.AddWithValue("$sid", sid);
            turnSeq = Convert.ToInt64(max.ExecuteScalar()) + 1;
        }
        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText =
                "INSERT OR IGNORE INTO turns(session_id, turn_id, turn_seq, iter_end, user_preview,"
                + " user_content, final_block_id, blocks, tools, failed, duration_ms, chars, status,"
                + " last_request_id, kind, removed_messages, updated_at) VALUES($sid, $tid, $seq, $iter,"
                + " $preview, $content, $final, $blocks, $tools, 0, 0, $chars, 'completed', $request,"
                + " 'turn', 0, $utc);";
            AddTurnParameters(
                insert,
                sid,
                snapshotTurnId,
                turnSeq,
                iteration,
                userPreview,
                userContent,
                finalBlockId,
                blockCount,
                toolCount,
                charCount,
                input.RequestId ?? _identity.TurnId,
                utc
            );
            insert.ExecuteNonQuery();
        }
        using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText =
                "UPDATE turns SET iter_end=$iter, user_preview=$preview, user_content=$content,"
                + " final_block_id=$final, blocks=$blocks, tools=$tools, chars=$chars, status='completed',"
                + " last_request_id=$request, updated_at=$utc WHERE session_id=$sid AND turn_id=$tid;";
            AddTurnParameters(
                update,
                sid,
                snapshotTurnId,
                turnSeq,
                iteration,
                userPreview,
                userContent,
                finalBlockId,
                blockCount,
                toolCount,
                charCount,
                input.RequestId ?? _identity.TurnId,
                utc
            );
            if (update.ExecuteNonQuery() == 0)
            {
                throw new RoleplayDomainException(
                    HaloErrorCodes.RoleplayCrossSessionWrite,
                    "回合标识属于其他会话"
                );
            }
        }
    }

    private static void AddTurnParameters(
        SqliteCommand cmd,
        string sid,
        string turnId,
        long turnSeq,
        int iteration,
        string userPreview,
        string userContent,
        string? finalBlockId,
        int blockCount,
        int toolCount,
        int charCount,
        string requestId,
        string utc
    )
    {
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$tid", turnId);
        cmd.Parameters.AddWithValue("$seq", turnSeq);
        cmd.Parameters.AddWithValue("$iter", iteration);
        cmd.Parameters.AddWithValue("$preview", userPreview);
        cmd.Parameters.AddWithValue("$content", userContent);
        cmd.Parameters.AddWithValue("$final", (object?)finalBlockId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$blocks", blockCount);
        cmd.Parameters.AddWithValue("$tools", toolCount);
        cmd.Parameters.AddWithValue("$chars", charCount);
        cmd.Parameters.AddWithValue("$request", requestId);
        cmd.Parameters.AddWithValue("$utc", utc);
    }

    private static long ReadMaxMessageSeq(SqliteConnection conn, SqliteTransaction tx, string sid)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
    }

    private static void InsertBlocks(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sid,
        string turnId,
        string blocksJson
    )
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(blocksJson);
        }
        catch (JsonException ex)
        {
            throw new RoleplayDomainException(
                HaloErrorCodes.ValidationFailed,
                "blocks JSON 解析失败：" + ex.Message
            );
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new RoleplayDomainException(
                    HaloErrorCodes.ValidationFailed,
                    "blocks JSON 必须是数组"
                );
            }
            int index = 0;
            foreach (JsonElement block in doc.RootElement.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    index++;
                    continue;
                }
                string blockId = GetString(block, "block_id", "blockId", "id") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(blockId))
                {
                    blockId = "blk_" + Guid.NewGuid().ToString("N");
                }
                string kind = NormalizeKind(GetString(block, "kind"));
                string tag = NormalizeTag(GetString(block, "tag"));
                int iter = GetInt(block, 0, "iter", "iteration");
                int seq = GetInt(block, index, "seq");
                bool? success = GetBoolOrNull(block, "success");
                if (!string.Equals(kind, "tool_result", StringComparison.Ordinal))
                {
                    success = null;
                }

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT OR REPLACE INTO blocks(session_id, block_id, turn_id, iter, seq, kind,"
                    + " tag, call_id, function_name, success, char_count, preview, content,"
                    + " content_ref, truncated)"
                    + " VALUES($sid, $bid, $tid, $iter, $seq, $kind, $tag, $call, $fn, $success,"
                    + " $chars, $preview, $content, $ref, $trunc);";
                cmd.Parameters.AddWithValue("$sid", sid);
                cmd.Parameters.AddWithValue("$bid", blockId);
                cmd.Parameters.AddWithValue("$tid", turnId);
                cmd.Parameters.AddWithValue("$iter", iter);
                cmd.Parameters.AddWithValue("$seq", seq);
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$tag", tag);
                cmd.Parameters.AddWithValue(
                    "$call",
                    (object?)GetString(block, "call_id", "callId") ?? DBNull.Value
                );
                cmd.Parameters.AddWithValue(
                    "$fn",
                    (object?)GetString(block, "function_name", "functionName") ?? DBNull.Value
                );
                cmd.Parameters.AddWithValue("$success", (object?)success ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$chars", GetInt(block, 0, "char_count", "charCount"));
                cmd.Parameters.AddWithValue(
                    "$preview",
                    GetString(block, "preview") ?? string.Empty
                );
                cmd.Parameters.AddWithValue(
                    "$content",
                    GetString(block, "content") ?? string.Empty
                );
                cmd.Parameters.AddWithValue(
                    "$ref",
                    (object?)GetString(block, "content_ref", "contentRef") ?? DBNull.Value
                );
                cmd.Parameters.AddWithValue("$trunc", GetBool(block, "truncated") ? 1 : 0);
                cmd.ExecuteNonQuery();
                index++;
            }
        }
    }

    private static string NormalizeKind(string? kind) =>
        kind != null && AllowedBlockKinds.Contains(kind) ? kind : "text";

    private static string NormalizeTag(string? tag) =>
        string.Equals(tag, "final", StringComparison.Ordinal) ? "final" : "process";

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            if (
                obj.TryGetProperty(name, out JsonElement el)
                && el.ValueKind == JsonValueKind.String
            )
            {
                return el.GetString();
            }
        }
        return null;
    }

    private static int GetInt(JsonElement obj, int fallback, params string[] names)
    {
        foreach (string name in names)
        {
            if (
                obj.TryGetProperty(name, out JsonElement el)
                && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out int value)
            )
            {
                return value;
            }
        }
        return fallback;
    }

    private static bool GetBool(JsonElement obj, string name)
    {
        return obj.TryGetProperty(name, out JsonElement el)
            && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            && el.GetBoolean();
    }

    private static bool? GetBoolOrNull(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.False)
        {
            return false;
        }
        return null;
    }

    private void StepTwo_ApplyStagedWrites(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplayTurnCommitInput input,
        string utc,
        string stagedChecksum
    )
    {
        string sid = _identity.SessionId;
        foreach (StagedWorldbookWrite write in input.StagedWrites.WorldbookWrites)
        {
            if (string.IsNullOrWhiteSpace(write.OriginalEntryId))
            {
                int nextOrder = ReadMaxWorldbookOrder(conn, tx, sid) + 1;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO worldbook(entry_id, session_id, source, card_id, key, content,"
                    + " order_no, enabled, version, updated_utc)"
                    + " VALUES($eid, $sid, 'model', NULL, $key, $content, $order, $enabled, 1, $utc);";
                cmd.Parameters.AddWithValue("$eid", write.EntryId);
                cmd.Parameters.AddWithValue("$sid", sid);
                cmd.Parameters.AddWithValue("$key", write.Key);
                cmd.Parameters.AddWithValue("$content", write.Content);
                cmd.Parameters.AddWithValue("$order", nextOrder);
                cmd.Parameters.AddWithValue("$enabled", write.Enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("$utc", utc);
                cmd.ExecuteNonQuery();
            }
            else
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "UPDATE worldbook SET key=$key, content=$content, enabled=$enabled,"
                    + " version=$ver, updated_utc=$utc"
                    + " WHERE session_id=$sid AND entry_id=$eid AND version=$expected;";
                cmd.Parameters.AddWithValue("$key", write.Key);
                cmd.Parameters.AddWithValue("$content", write.Content);
                cmd.Parameters.AddWithValue("$enabled", write.Enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("$ver", write.ResultVersion);
                cmd.Parameters.AddWithValue("$utc", utc);
                cmd.Parameters.AddWithValue("$sid", sid);
                cmd.Parameters.AddWithValue("$eid", write.OriginalEntryId);
                cmd.Parameters.AddWithValue("$expected", write.ExpectedVersion);
                if (cmd.ExecuteNonQuery() == 0)
                {
                    if (EntryExistsInSession(conn, tx, sid, write.OriginalEntryId))
                    {
                        throw new RoleplayDomainException(
                            HaloErrorCodes.RoleplayWriteConflict,
                            "世界书版本冲突：" + write.OriginalEntryId
                        );
                    }
                    throw new RoleplayDomainException(
                        HaloErrorCodes.RoleplayCrossSessionWrite,
                        "世界书条目不属于当前会话：" + write.OriginalEntryId
                    );
                }
            }

            using var log = conn.CreateCommand();
            log.Transaction = tx;
            log.CommandText =
                "INSERT INTO worldbook_change_log(change_id, session_id, source, op, target_id,"
                + " before_json, after_json, origin_turn_id, origin_call_id, changed_utc)"
                + " VALUES($cid, $sid, 'model', 'upsert', $tid, NULL, $after, $turn, $call, $utc);";
            log.Parameters.AddWithValue("$cid", "chg_" + Guid.NewGuid().ToString("N"));
            log.Parameters.AddWithValue("$sid", sid);
            log.Parameters.AddWithValue("$tid", write.EntryId);
            log.Parameters.AddWithValue(
                "$after",
                JsonSerializer.Serialize(
                    new
                    {
                        entry_id = write.EntryId,
                        key = write.Key,
                        content = write.Content,
                        enabled = write.Enabled,
                        version = write.ResultVersion,
                        checksum = stagedChecksum,
                    }
                )
            );
            log.Parameters.AddWithValue("$turn", write.TurnId);
            log.Parameters.AddWithValue("$call", write.CallId);
            log.Parameters.AddWithValue("$utc", utc);
            log.ExecuteNonQuery();
        }

        foreach (StagedEventWrite write in input.StagedWrites.EventWrites)
        {
            using (var exists = conn.CreateCommand())
            {
                exists.Transaction = tx;
                exists.CommandText =
                    "SELECT COUNT(*) FROM events WHERE session_id=$sid AND origin_call_id=$call;";
                exists.Parameters.AddWithValue("$sid", sid);
                exists.Parameters.AddWithValue("$call", write.CallId);
                if (Convert.ToInt64(exists.ExecuteScalar()) > 0)
                {
                    // 重放：origin_call_id 唯一，幂等跳过。
                    continue;
                }
            }

            long nextSeq = ReadMaxEventSeq(conn, tx, sid) + 1;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO events(event_id, session_id, happened_utc, summary, tag, seq, source,"
                + " origin_turn_id, origin_call_id)"
                + " VALUES($eid, $sid, $utc, $summary, $tag, $seq, 'model', $turn, $call);";
            cmd.Parameters.AddWithValue("$eid", write.EventId);
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$utc", utc);
            cmd.Parameters.AddWithValue("$summary", write.Summary);
            cmd.Parameters.AddWithValue("$tag", (object?)write.Tag ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$seq", nextSeq);
            cmd.Parameters.AddWithValue("$turn", write.TurnId);
            cmd.Parameters.AddWithValue("$call", write.CallId);
            cmd.ExecuteNonQuery();
        }
    }

    private static bool EntryExistsInSession(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sid,
        string entryId
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM worldbook WHERE session_id=$sid AND entry_id=$eid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$eid", entryId);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static int ReadMaxWorldbookOrder(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sid
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(order_no), 0) FROM worldbook WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt32(value);
    }

    private static long ReadMaxEventSeq(SqliteConnection conn, SqliteTransaction tx, string sid)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM events WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
    }

    private StatePayload StepThree_RecomputeState(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplayTurnCommitInput input,
        string utc
    )
    {
        string sid = _identity.SessionId;
        string? previousStateJson = null;
        bool setupComplete = input.SetupComplete;
        bool cardLocked = input.CardLocked;
        string? activeCardId = input.ActiveCardId;
        using (var config = conn.CreateCommand())
        {
            config.Transaction = tx;
            config.CommandText =
                "SELECT state_json, setup_complete, active_card_id, card_locked FROM session_config"
                + " WHERE session_id=$sid;";
            config.Parameters.AddWithValue("$sid", sid);
            using SqliteDataReader reader = config.ExecuteReader();
            if (reader.Read())
            {
                previousStateJson = reader.IsDBNull(0) ? null : reader.GetString(0);
                setupComplete = reader.GetInt32(1) != 0;
                activeCardId = reader.IsDBNull(2) ? null : reader.GetString(2);
                cardLocked = reader.GetInt32(3) != 0;
            }
        }

        var worldbook = new List<WorldbookStateItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "SELECT entry_id, key, content, enabled, order_no, version, source, card_id, updated_utc"
                + " FROM worldbook WHERE session_id=$sid ORDER BY order_no, key;";
            cmd.Parameters.AddWithValue("$sid", sid);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                worldbook.Add(
                    new WorldbookStateItem(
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
        }

        var events = new List<EventStateItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                "SELECT event_id, happened_utc, seq, summary, tag, source, origin_turn_id, origin_call_id"
                + " FROM events WHERE session_id=$sid ORDER BY seq;";
            cmd.Parameters.AddWithValue("$sid", sid);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                events.Add(
                    new EventStateItem(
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
        }

        string snapshotTurnId = string.IsNullOrWhiteSpace(input.SnapshotTurnId)
            ? input.TurnId
            : input.SnapshotTurnId;
        string? fingerprint = ReadCardFingerprint(conn, tx, activeCardId);
        var state = new StatePayload(
            worldbook,
            events,
            setupComplete,
            cardLocked,
            activeCardId,
            fingerprint,
            sid,
            snapshotTurnId,
            input.ProviderId,
            input.ModelId,
            false
        );
        string stateJson = JsonSerializer.Serialize(state, JsonOptions);
        string runtimeKey = RuntimeStateKey(state);
        string? previousRuntimeKey =
            previousStateJson == null
                ? null
                : RuntimeStateKey(
                    JsonSerializer.Deserialize<StatePayload>(previousStateJson, JsonOptions)
                );
        bool stateChanged =
            previousRuntimeKey == null
                ? !input.StagedWrites.IsEmpty
                    || worldbook.Count > 0
                    || events.Count > 0
                    || setupComplete != input.SetupComplete
                    || cardLocked != input.CardLocked
                    || !string.Equals(activeCardId, input.ActiveCardId, StringComparison.Ordinal)
                : !string.Equals(previousRuntimeKey, runtimeKey, StringComparison.Ordinal);
        state = state with { StateChanged = stateChanged };
        stateJson = JsonSerializer.Serialize(state, JsonOptions);
        string orderJson = JsonSerializer.Serialize(worldbook.Select(w => w.EntryId).ToList());

        using var write = conn.CreateCommand();
        write.Transaction = tx;
        write.CommandText =
            "INSERT INTO session_config(session_id, setup_complete, active_card_id, card_locked,"
            + " state_json, worldbook_order_json, updated_utc)"
            + " VALUES($sid, $setup, $card, $locked, $state, $order, $utc)"
            + " ON CONFLICT(session_id) DO UPDATE SET"
            + " setup_complete=excluded.setup_complete,"
            + " state_json=excluded.state_json,"
            + " worldbook_order_json=excluded.worldbook_order_json,"
            + " updated_utc=excluded.updated_utc;";
        write.Parameters.AddWithValue("$sid", sid);
        write.Parameters.AddWithValue("$setup", setupComplete ? 1 : 0);
        write.Parameters.AddWithValue("$card", (object?)activeCardId ?? DBNull.Value);
        write.Parameters.AddWithValue("$locked", cardLocked ? 1 : 0);
        write.Parameters.AddWithValue("$state", stateJson);
        write.Parameters.AddWithValue("$order", orderJson);
        write.Parameters.AddWithValue("$utc", utc);
        write.ExecuteNonQuery();
        return state;
    }

    private static string RuntimeStateKey(StatePayload? state)
    {
        if (state == null)
        {
            return string.Empty;
        }
        return JsonSerializer.Serialize(
            new
            {
                state.Worldbook,
                state.Events,
                state.SetupComplete,
                state.CardLocked,
                state.ActiveCardId,
                state.CardFingerprint,
            },
            JsonOptions
        );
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

    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, };

    private string? StepFour_FreezeSnapshot(
        SqliteConnection conn,
        SqliteTransaction tx,
        RoleplayTurnCommitInput input,
        StatePayload state,
        string utc
    )
    {
        string sid = _identity.SessionId;
        long nextSnapshotSeq = ReadMaxSnapshotSeq(conn, tx, sid) + 1;
        string? sourceSnapshotId = ReadLatestSnapshotId(conn, tx, sid);
        string snapshotTurnId = string.IsNullOrWhiteSpace(input.SnapshotTurnId)
            ? input.TurnId
            : input.SnapshotTurnId;
        string worldbookJson = JsonSerializer.Serialize(state.Worldbook, JsonOptions);
        string eventsJson = JsonSerializer.Serialize(state.Events, JsonOptions);
        string stateJson = JsonSerializer.Serialize(state, JsonOptions);
        var snapshot = new RoleplaySnapshotRecord
        {
            SnapshotId = RoleplaySnapshotCodec.NewSnapshotId(),
            SessionId = sid,
            TurnId = snapshotTurnId,
            SnapshotSeq = nextSnapshotSeq,
            Kind = "turn_end",
            SourceSnapshotId = sourceSnapshotId,
            WorldbookJson = worldbookJson,
            EventsJson = eventsJson,
            StateJson = stateJson,
            ActiveCardId = state.ActiveCardId,
            CardLocked = state.CardLocked,
            SetupComplete = state.SetupComplete,
            ProviderId = state.ProviderId,
            ModelId = state.ModelId,
            SchemaVersion = RoleplaySnapshotCodec.CurrentSchemaVersion,
            CreatedUtc = utc,
        };
        snapshot = snapshot with
        {
            ContentHash = RoleplaySnapshotCodec.ComputeContentHash(snapshot),
        };

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT INTO turn_snapshot(snapshot_id, session_id, turn_id, snapshot_seq, kind,"
            + " source_snapshot_id, content_hash, worldbook_json, events_json, state_json,"
            + " active_card_id, card_locked, setup_complete, provider_id, model_id,"
            + " schema_version, created_utc)"
            + " VALUES($id, $sid, $tid, $seq, 'turn_end', $src, $hash, $wb, $ev, $state,"
            + " $card, $locked, $setup, $provider, $model, 1, $utc);";
        cmd.Parameters.AddWithValue("$id", snapshot.SnapshotId);
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$tid", snapshotTurnId);
        cmd.Parameters.AddWithValue("$seq", nextSnapshotSeq);
        cmd.Parameters.AddWithValue("$src", (object?)sourceSnapshotId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        cmd.Parameters.AddWithValue("$wb", worldbookJson);
        cmd.Parameters.AddWithValue("$ev", eventsJson);
        cmd.Parameters.AddWithValue("$state", stateJson);
        cmd.Parameters.AddWithValue("$card", (object?)state.ActiveCardId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$locked", state.CardLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$setup", state.SetupComplete ? 1 : 0);
        cmd.Parameters.AddWithValue("$provider", (object?)state.ProviderId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)state.ModelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$utc", utc);
        cmd.ExecuteNonQuery();
        return snapshot.SnapshotId;
    }

    private static long ReadMaxSnapshotSeq(SqliteConnection conn, SqliteTransaction tx, string sid)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT COALESCE(MAX(snapshot_seq), 0) FROM turn_snapshot WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
    }

    private static string? ReadLatestSnapshotId(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sid
    )
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "SELECT snapshot_id FROM turn_snapshot WHERE session_id=$sid"
            + " ORDER BY snapshot_seq DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    private sealed record WorldbookStateItem(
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

    private sealed record EventStateItem(
        string EventId,
        string HappenedUtc,
        long Seq,
        string Summary,
        string? Tag,
        string? Source,
        string? OriginTurnId,
        string? OriginCallId
    );

    private sealed record StatePayload(
        List<WorldbookStateItem> Worldbook,
        List<EventStateItem> Events,
        bool SetupComplete,
        bool CardLocked,
        string? ActiveCardId,
        string? CardFingerprint,
        string? SourceSessionId,
        string? SourceTurnId,
        string? ProviderId,
        string? ModelId,
        [property: System.Text.Json.Serialization.JsonIgnore] bool StateChanged
    );
}
