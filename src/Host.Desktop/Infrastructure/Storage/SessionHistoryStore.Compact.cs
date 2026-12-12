using System.Diagnostics;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using Host.Desktop.Core.Models;
using Microsoft.Data.Sqlite;

namespace Host.Desktop.Infrastructure.Storage;

/// <summary>P007：压缩桩读写（存储层只认表与列，不认识业务）。</summary>
public sealed partial class SessionHistoryStore
{
    /// <summary>最后一个桩的 seq（无桩返回 null）。DB 快路径的唯一查询点。</summary>
    public async Task<long?> GetLastCompactStubSeqAsync(
        string ws,
        string sess,
        CancellationToken ct = default
    )
    {
        _db.EnsureWorkspaceDatabase(ws);
        using var conn = _db.OpenWorkspace(ws);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT MAX(seq) FROM messages WHERE session_id = $sid AND kind='compact_stub';";
        cmd.Parameters.AddWithValue("$sid", sess ?? string.Empty);
        object? v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (v == null || v == DBNull.Value)
            return null;
        return Convert.ToInt64(v);
    }

    /// <summary>最后一个桩的完整视图；turn 只取与消息 id 精确匹配的 compact 轮。</summary>
    public async Task<CompactStubInfo?> GetLastCompactStubAsync(
        string ws,
        string sess,
        CancellationToken ct = default
    )
    {
        _db.EnsureWorkspaceDatabase(ws);
        using var conn = _db.OpenWorkspace(ws);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT m.id, m.seq, m.content, m.input_tokens, m.output_tokens, m.cached_tokens, m.meta_json, m.created_utc, t.turn_id"
            + " FROM messages m LEFT JOIN turns t"
            + " ON t.session_id = m.session_id AND t.turn_id = 'cturn-' || m.id AND t.kind = 'compact'"
            + " WHERE m.session_id = $sid AND m.kind='compact_stub' ORDER BY m.seq DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sess ?? string.Empty);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return null;
        string msgId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        if (string.IsNullOrWhiteSpace(msgId))
            return null;
        long? seq = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        string summary = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        long inTok = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
        long outTok = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
        long cached = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
        string? metaJson = reader.IsDBNull(6) ? null : reader.GetString(6);
        DateTime created = DateTime.UtcNow;
        if (!reader.IsDBNull(7))
        {
            try
            {
                string raw = reader.GetString(7);
                if (
                    !DateTime.TryParse(
                        raw,
                        null,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var p
                    )
                )
                    DateTime.TryParse(raw, out p);
                if (p != default)
                    created = p;
            }
            catch { }
        }

        int removed = 0;
        int summaryTokens = (int)outTok;
        int promptTokens = (int)inTok;
        int cachedTokens = (int)cached;
        if (!string.IsNullOrWhiteSpace(metaJson))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<CompactStubMeta>(
                    metaJson,
                    HaloJsonOptions.CompactCamelCase
                );
                if (meta != null)
                {
                    removed = meta.RemovedCount;
                    if (meta.SummaryTokens > 0)
                        summaryTokens = meta.SummaryTokens;
                    if (meta.PromptTokens > 0)
                        promptTokens = meta.PromptTokens;
                    if (meta.CachedTokens > 0)
                        cachedTokens = meta.CachedTokens;
                }
            }
            catch { }
        }

        bool hasMatchingTurn = !reader.IsDBNull(8);
        string turnId = hasMatchingTurn ? reader.GetString(8) : string.Empty;
        return new CompactStubInfo
        {
            MessageId = msgId,
            TurnId = turnId,
            HasMatchingTurn = hasMatchingTurn,
            Seq = seq,
            Summary = summary,
            SummaryTokens = summaryTokens,
            PromptTokens = promptTokens,
            CachedTokens = cachedTokens,
            RemovedCount = removed,
            CreatedAtUtc = created,
        };
    }

    /// <summary>读取两条边界消息的真实 seq；任一缺失时对应边界返回 null。</summary>
    public async Task<(long? FromSeq, long? ToSeq)> GetMessageSequenceRangeAsync(
        string ws,
        string sess,
        string fromMessageId,
        string toMessageId,
        CancellationToken ct = default
    )
    {
        _db.EnsureWorkspaceDatabase(ws);
        using var conn = _db.OpenWorkspace(ws);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT"
            + " (SELECT seq FROM messages WHERE session_id=$sid AND id=$from LIMIT 1),"
            + " (SELECT seq FROM messages WHERE session_id=$sid AND id=$to LIMIT 1);";
        cmd.Parameters.AddWithValue("$sid", sess ?? string.Empty);
        cmd.Parameters.AddWithValue("$from", fromMessageId ?? string.Empty);
        cmd.Parameters.AddWithValue("$to", toMessageId ?? string.Empty);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return (null, null);
        return (
            reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1)
        );
    }

    /// <summary>按 seq 增量读（seq &gt;= sinceSeq，ORDER BY seq）。</summary>
    public async Task<List<UnifiedChatMessage>> GetMessagesSinceSeqAsync(
        string ws,
        string sess,
        long sinceSeq,
        CancellationToken ct = default
    )
    {
        var result = new List<UnifiedChatMessage>();
        _db.EnsureWorkspaceDatabase(ws);
        using var conn = _db.OpenWorkspace(ws);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, role, content, reasoning, tool_calls_json, tool_call_id, name, images_json, input_tokens, output_tokens, cached_tokens, kind, meta_json, created_utc"
            + " FROM messages WHERE session_id = $sid AND seq >= $since ORDER BY seq;";
        cmd.Parameters.AddWithValue("$sid", sess ?? string.Empty);
        cmd.Parameters.AddWithValue("$since", sinceSeq);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var msg = MapCompactMessage(reader);
                if (msg != null)
                    result.Add(msg);
            }
            catch { }
        }
        return result;
    }

    /// <summary>桩 + 桩 turn 的单事务写入（messages INSERT OR IGNORE + turns UPSERT）。</summary>
    public async Task<long> InsertCompactStubAsync(
        string ws,
        string sess,
        UnifiedChatMessage stubMessage,
        TurnSummary stubTurn,
        CancellationToken ct = default
    )
    {
        if (stubMessage == null || string.IsNullOrWhiteSpace(stubMessage.Id))
            throw new ArgumentException("桩消息不能为空", nameof(stubMessage));
        if (stubTurn == null || string.IsNullOrWhiteSpace(stubTurn.TurnId))
            throw new ArgumentException("桩轮不能为空", nameof(stubTurn));
        var gate = GetWriteLock(ws, sess);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        try
        {
            _db.EnsureWorkspaceDatabase(ws);
            return await ExecuteWithBusyRetryAsync(
                    attempt =>
                    {
                        using var conn = _db.OpenWorkspace(ws);
                        using var tx = conn.BeginTransaction();
                        InsertMessages(conn, tx, sess, new[] { stubMessage });
                        long turnSeq = ResolveTurnSeq(conn, tx, sess, stubTurn);
                        UpsertTurn(conn, tx, sess, stubTurn, turnSeq);
                        tx.Commit();
                        try
                        {
                            HaloLogger.App.Info(
                                "[Compact] compact.stub.commit.succeeded ws="
                                    + ws
                                    + " sess="
                                    + sess
                                    + " msg="
                                    + stubMessage.Id
                                    + " turn="
                                    + stubTurn.TurnId
                                    + " attempt="
                                    + attempt
                                    + " elapsedMs="
                                    + watch.ElapsedMilliseconds
                            );
                        }
                        catch { }
                        return Task.FromResult(turnSeq);
                    },
                    ct
                )
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>P007：DB 行→实体映射（与 GetMessagesAsync 同一列序，避免列漂移；仓储快路径复用）。</summary>
    internal static UnifiedChatMessage? MapCompactMessage(SqliteDataReader reader)
    {
        string id = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        if (string.IsNullOrWhiteSpace(id))
            return null;
        DateTime createdUtc = DateTime.UtcNow;
        if (!reader.IsDBNull(13))
        {
            try
            {
                string rawUtc = reader.GetString(13);
                if (
                    !DateTime.TryParse(
                        rawUtc,
                        null,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var parsedUtc
                    )
                )
                    DateTime.TryParse(rawUtc, out parsedUtc);
                if (parsedUtc != default)
                    createdUtc = parsedUtc;
            }
            catch { }
        }
        var msg = new UnifiedChatMessage { Id = id, CreatedAtUtc = createdUtc };
        msg.Role = reader.IsDBNull(1) ? "assistant" : reader.GetString(1);
        msg.Content = reader.IsDBNull(2) ? null : reader.GetString(2);
        msg.ReasoningContent = reader.IsDBNull(3) ? null : reader.GetString(3);
        if (!reader.IsDBNull(4))
        {
            string toolsJson = reader.GetString(4);
            if (!string.IsNullOrWhiteSpace(toolsJson))
            {
                try
                {
                    msg.ToolCalls = JsonSerializer.Deserialize<List<UnifiedToolCall>>(
                        toolsJson,
                        HaloJsonOptions.CompactCamelCase
                    );
                }
                catch { }
            }
        }
        if (!reader.IsDBNull(5))
            msg.ToolCallId = reader.GetString(5);
        if (!reader.IsDBNull(6))
            msg.Name = reader.GetString(6);
        if (!reader.IsDBNull(7))
        {
            try
            {
                msg.Images = JsonSerializer.Deserialize<List<ChatImageRef>>(
                    reader.GetString(7),
                    HaloJsonOptions.CompactCamelCase
                );
            }
            catch { }
        }
        if (!reader.IsDBNull(8))
            msg.InputTokens = reader.GetInt64(8);
        if (!reader.IsDBNull(9))
            msg.OutputTokens = reader.GetInt64(9);
        if (!reader.IsDBNull(10))
            msg.CachedTokens = reader.GetInt64(10);
        if (!reader.IsDBNull(11))
            msg.Kind = reader.GetString(11);
        if (!reader.IsDBNull(12))
            msg.MetaJson = reader.GetString(12);
        return msg;
    }
}
