using System.Collections.Concurrent;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 回合作用域 staging：构造绑定空间存储门面与服务端身份。写工具只入内存并按 call.Id 去重
/// （零 SQL 写），读工具把已提交库与 staging overlay 合成为 read-your-own-writes 视图。
/// 同一会话的 staging 从首次使用起持有 per-session 信号量直到 Commit/Discard/Dispose。
/// </summary>
public sealed class RoleplayTurnStaging : IRoleplayTurnStaging
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SessionLocks =
        new(StringComparer.Ordinal);

    private readonly RoleplayStorage _storage;
    private readonly RoleplayToolIdentity _identity;
    private readonly SemaphoreSlim _sessionLock;
    private readonly object _sync = new();
    private readonly Dictionary<string, StagedWorldbookWrite> _worldbookByCall =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, StagedEventWrite> _eventsByCall =
        new(StringComparer.Ordinal);

    private bool _lockHeld;
    private bool _discarded;
    private bool _committed;

    public RoleplayTurnStaging(RoleplayStorage storage, RoleplayToolIdentity identity)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        if (
            !string.Equals(
                storage.SpaceInstanceId,
                identity.SpaceInstanceId,
                StringComparison.Ordinal
            )
        )
        {
            throw new ArgumentException("空间实例身份与存储门面不一致", nameof(identity));
        }
        _sessionLock = SessionLocks.GetOrAdd(identity.SessionId, _ => new SemaphoreSlim(1, 1));
    }

    public bool IsStagingEmpty
    {
        get
        {
            lock (_sync)
            {
                return _discarded || (_worldbookByCall.Count == 0 && _eventsByCall.Count == 0);
            }
        }
    }

    private void ThrowIfInactive()
    {
        if (_discarded || _committed)
        {
            throw new RoleplayDomainException(
                HaloErrorCodes.RoleplayStagingUnavailable,
                "回合 staging 已丢弃或已提交"
            );
        }
    }

    private async Task EnsureActiveAsync(CancellationToken ct)
    {
        ThrowIfInactive();
        if (_lockHeld)
        {
            return;
        }
        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        lock (_sync)
        {
            if (_discarded || _committed)
            {
                _sessionLock.Release();
                ThrowIfInactive();
            }
            _lockHeld = true;
        }
    }

    private void ReleaseLock()
    {
        bool release = false;
        lock (_sync)
        {
            if (_lockHeld)
            {
                _lockHeld = false;
                release = true;
            }
        }
        if (release)
        {
            _sessionLock.Release();
        }
    }

    public async Task<WorldbookQueryProjection> QueryWorldbookAsync(
        WorldbookQuery query,
        CancellationToken ct = default
    )
    {
        await EnsureActiveAsync(ct).ConfigureAwait(false);
        try
        {
            _storage.EnsureDatabase();
            string sid = _identity.SessionId;
            var merged = new Dictionary<string, WorldbookEntryProjection>(StringComparer.Ordinal);
            var ordered = new List<WorldbookEntryProjection>();

            using (var conn = _storage.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT entry_id, key, content, enabled, order_no, version, source"
                    + " FROM worldbook WHERE session_id=$sid ORDER BY order_no, key;";
                cmd.Parameters.AddWithValue("$sid", sid);
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var entry = new WorldbookEntryProjection
                    {
                        EntryId = reader.GetString(0),
                        Key = reader.GetString(1),
                        Content = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        Enabled = reader.GetInt32(3) != 0,
                        Order = reader.GetInt32(4),
                        Version = reader.GetInt32(5),
                        Source = reader.IsDBNull(6) ? null : reader.GetString(6),
                        Staged = false,
                    };
                    merged[entry.EntryId] = entry;
                    ordered.Add(entry);
                }
            }

            lock (_sync)
            {
                ThrowIfInactive();
                int stagedOrder = ordered.Count == 0 ? 1 : ordered.Max(e => e.Order) + 1;
                foreach (StagedWorldbookWrite write in _worldbookByCall.Values)
                {
                    var entry = new WorldbookEntryProjection
                    {
                        EntryId = write.EntryId,
                        Key = write.Key,
                        Content = write.Content,
                        Enabled = write.Enabled,
                        Order = merged.TryGetValue(write.EntryId, out var prior)
                            ? prior.Order
                            : stagedOrder++,
                        Version = write.ResultVersion,
                        Source = "model",
                        Staged = true,
                    };
                    if (merged.ContainsKey(write.EntryId))
                    {
                        int index = ordered.FindIndex(e => e.EntryId == write.EntryId);
                        ordered[index] = entry;
                    }
                    else
                    {
                        ordered.Add(entry);
                    }
                    merged[write.EntryId] = entry;
                }
            }

            IEnumerable<WorldbookEntryProjection> filtered = ordered;
            if (!string.IsNullOrWhiteSpace(query.Query))
            {
                string needle = query.Query;
                filtered = filtered.Where(e =>
                    e.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || e.Content.Contains(needle, StringComparison.OrdinalIgnoreCase)
                );
            }
            if (!query.IncludeDisabled)
            {
                filtered = filtered.Where(e => e.Enabled);
            }

            var list = filtered.ToList();
            if (!string.IsNullOrWhiteSpace(query.Cursor))
            {
                int cursor = list.FindIndex(e => e.EntryId == query.Cursor);
                list =
                    cursor >= 0
                        ? list.Skip(cursor + 1).ToList()
                        : new List<WorldbookEntryProjection>();
            }
            int total = list.Count;
            int take = Math.Clamp(query.Limit, 1, 100);
            var page = list.Take(take).ToList();
            string? next = list.Count > take ? page[^1].EntryId : null;
            return new WorldbookQueryProjection
            {
                Entries = page,
                NextCursor = next,
                Total = total,
            };
        }
        catch (RoleplayDomainException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RoleplayDomainException(HaloErrorCodes.Internal, "世界书查询失败：" + ex.Message, ex);
        }
    }

    public async Task<WorldbookUpsertReceipt> StageWorldbookUpsertAsync(
        WorldbookUpsert input,
        CancellationToken ct = default
    )
    {
        await EnsureActiveAsync(ct).ConfigureAwait(false);
        if (input == null || string.IsNullOrWhiteSpace(input.CallId))
        {
            throw new RoleplayDomainException(HaloErrorCodes.RoleplayToolParamDenied, "写入缺少调用标识");
        }

        // 越权/版本预检：带 entry_id 的更新必须命中本会话，否则 fail-closed。
        bool isUpdate = !string.IsNullOrWhiteSpace(input.EntryId);
        if (isUpdate)
        {
            _storage.EnsureDatabase();
            using var conn = _storage.OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT version FROM worldbook WHERE session_id=$sid AND entry_id=$eid;";
            cmd.Parameters.AddWithValue("$sid", _identity.SessionId);
            cmd.Parameters.AddWithValue("$eid", input.EntryId!);
            object? value = cmd.ExecuteScalar();
            if (value == null || value == DBNull.Value)
            {
                throw new RoleplayDomainException(
                    HaloErrorCodes.RoleplayCrossSessionWrite,
                    "世界书条目不属于当前会话：" + input.EntryId
                );
            }
            if (Convert.ToInt32(value) != input.ExpectedVersion)
            {
                throw new RoleplayDomainException(
                    HaloErrorCodes.RoleplayWriteConflict,
                    "世界书版本冲突：" + input.EntryId
                );
            }
        }

        lock (_sync)
        {
            ThrowIfInactive();
            if (_worldbookByCall.TryGetValue(input.CallId, out StagedWorldbookWrite? existing))
            {
                return ToReceipt(existing);
            }
            string entryId = isUpdate ? input.EntryId! : "wb_" + Guid.NewGuid().ToString("N");
            var write = new StagedWorldbookWrite
            {
                EntryId = entryId,
                OriginalEntryId = isUpdate ? input.EntryId : null,
                Key = input.Key,
                Content = input.Content,
                Enabled = input.Enabled,
                ExpectedVersion = input.ExpectedVersion,
                ResultVersion = isUpdate ? input.ExpectedVersion + 1 : 1,
                CallId = input.CallId,
                TurnId = string.IsNullOrWhiteSpace(input.TurnId) ? _identity.TurnId : input.TurnId,
            };
            _worldbookByCall[input.CallId] = write;
            return ToReceipt(write);
        }
    }

    private static WorldbookUpsertReceipt ToReceipt(StagedWorldbookWrite write) =>
        new()
        {
            EntryId = write.EntryId,
            Version = write.ResultVersion,
            Staged = true,
            TurnId = write.TurnId,
            CallId = write.CallId,
        };

    public async Task<EventQueryProjection> QueryEventsAsync(
        EventQuery query,
        CancellationToken ct = default
    )
    {
        await EnsureActiveAsync(ct).ConfigureAwait(false);
        try
        {
            _storage.EnsureDatabase();
            var merged = new List<EventProjection>();
            using (var conn = _storage.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT seq, summary, tag, source, origin_turn_id FROM events"
                    + " WHERE session_id=$sid AND seq>$since ORDER BY seq;";
                cmd.Parameters.AddWithValue("$sid", _identity.SessionId);
                cmd.Parameters.AddWithValue("$since", query.SinceSeq);
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    merged.Add(
                        new EventProjection
                        {
                            Seq = reader.GetInt64(0),
                            Summary = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                            Tag = reader.IsDBNull(2) ? null : reader.GetString(2),
                            Source = reader.IsDBNull(3) ? null : reader.GetString(3),
                            OriginTurnId = reader.IsDBNull(4) ? null : reader.GetString(4),
                            Staged = false,
                        }
                    );
                }
            }

            lock (_sync)
            {
                ThrowIfInactive();
                foreach (StagedEventWrite write in _eventsByCall.Values)
                {
                    if (write.Seq <= query.SinceSeq)
                    {
                        continue;
                    }
                    merged.Add(
                        new EventProjection
                        {
                            Seq = write.Seq,
                            Summary = write.Summary,
                            Tag = write.Tag,
                            Source = "model",
                            OriginTurnId = write.TurnId,
                            Staged = true,
                        }
                    );
                }
            }

            IEnumerable<EventProjection> filtered = merged;
            if (!string.IsNullOrWhiteSpace(query.Tag))
            {
                string tag = query.Tag;
                filtered = filtered.Where(e => string.Equals(e.Tag, tag, StringComparison.Ordinal));
            }
            var sorted = filtered.OrderBy(e => e.Seq).ToList();
            int take = Math.Clamp(query.Limit, 1, 200);
            var page = sorted.Take(take).ToList();
            bool hasMore = sorted.Count > take;
            long next = page.Count == 0 ? query.SinceSeq : page[^1].Seq;
            return new EventQueryProjection
            {
                Events = page,
                NextSinceSeq = next,
                HasMore = hasMore,
            };
        }
        catch (RoleplayDomainException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RoleplayDomainException(HaloErrorCodes.Internal, "事件查询失败：" + ex.Message, ex);
        }
    }

    public async Task<EventAppendReceipt> StageEventAppendAsync(
        EventAppend input,
        CancellationToken ct = default
    )
    {
        await EnsureActiveAsync(ct).ConfigureAwait(false);
        if (input == null || string.IsNullOrWhiteSpace(input.CallId))
        {
            throw new RoleplayDomainException(HaloErrorCodes.RoleplayToolParamDenied, "追加缺少调用标识");
        }
        lock (_sync)
        {
            ThrowIfInactive();
            if (_eventsByCall.TryGetValue(input.CallId, out StagedEventWrite? existing))
            {
                return ToReceipt(existing);
            }
        }

        // 占位 seq 由已提交库最大 seq + overlay 规模推出，保证 overlay 内升序可见。
        _storage.EnsureDatabase();
        long maxSeq;
        using (var conn = _storage.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM events WHERE session_id=$sid;";
            cmd.Parameters.AddWithValue("$sid", _identity.SessionId);
            object? value = cmd.ExecuteScalar();
            maxSeq = value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
        }

        lock (_sync)
        {
            ThrowIfInactive();
            if (_eventsByCall.TryGetValue(input.CallId, out StagedEventWrite? existing))
            {
                return ToReceipt(existing);
            }
            var write = new StagedEventWrite
            {
                EventId = "evt_" + Guid.NewGuid().ToString("N"),
                Seq = maxSeq + _eventsByCall.Count + 1,
                Summary = input.Summary,
                Tag = input.Tag,
                CallId = input.CallId,
                TurnId = string.IsNullOrWhiteSpace(input.TurnId) ? _identity.TurnId : input.TurnId,
            };
            _eventsByCall[input.CallId] = write;
            return ToReceipt(write);
        }
    }

    private static EventAppendReceipt ToReceipt(StagedEventWrite write) =>
        new()
        {
            Seq = write.Seq,
            EventId = write.EventId,
            Staged = true,
            TurnId = write.TurnId,
            CallId = write.CallId,
        };

    public async Task CommitAsync(RoleplayTurnCommitInput input, CancellationToken ct = default)
    {
        await EnsureActiveAsync(ct).ConfigureAwait(false);
        try
        {
            RoleplayStagedWrites writes;
            lock (_sync)
            {
                ThrowIfInactive();
                writes = new RoleplayStagedWrites
                {
                    WorldbookWrites = _worldbookByCall.Values.ToList(),
                    EventWrites = _eventsByCall.Values.ToList(),
                };
            }
            RoleplayTurnCommitInput enriched = input with { StagedWrites = writes };
            var committer = new RoleplayTurnCommitter(_storage, _identity);
            RoleplayCommitResult result = await committer
                .CommitAsync(enriched, ct)
                .ConfigureAwait(false);
            if (!result.Success)
            {
                Discard();
                throw new RoleplayDomainException(
                    result.ErrorCode ?? HaloErrorCodes.Internal,
                    result.ErrorMessage ?? "回合提交失败"
                );
            }
            lock (_sync)
            {
                _committed = true;
            }
            ReleaseLock();
        }
        catch (RoleplayDomainException)
        {
            Discard();
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Discard();
            throw new RoleplayDomainException(HaloErrorCodes.Cancelled, "回合提交被取消");
        }
        catch (Exception ex)
        {
            Discard();
            throw new RoleplayDomainException(HaloErrorCodes.Internal, "回合提交失败：" + ex.Message, ex);
        }
    }

    public void Discard()
    {
        lock (_sync)
        {
            _discarded = true;
            _worldbookByCall.Clear();
            _eventsByCall.Clear();
        }
        ReleaseLock();
    }

    public void Dispose() => Discard();
}
