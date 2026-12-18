#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Roleplay;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 回合末 staging 原子固化验收：read-your-own-writes、提交前隔离、单事务五步、
/// 越权写拒绝、call_id 幂等、失败丢弃。只用临时数据根，不触碰存量工作区库。
/// </summary>
public sealed class RoleplayTurnStagingTests : IDisposable
{
    private const string RpWs = "rp_20261216_staging001";
    private const string Sid = "sess_staging";
    private const string Turn = "turn_staging";

    private readonly string _root;
    private readonly StoragePathManager _storage;
    private readonly RoleplayStorage _store;

    public RoleplayTurnStagingTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpStaging_" + tag);
        Directory.CreateDirectory(_root);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_root, "boot.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _store = (RoleplayStorage)new RoleplayStoreFactory(_storage).Create(RpWs);
        _store.EnsureDatabase();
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

    private static RoleplayToolIdentity Id(string call, string? sid = null) =>
        new(RpWs, sid ?? Sid, Turn, call);

    private static RoleplayTurnCommitInput CommitInput() =>
        new()
        {
            SpaceInstanceId = RpWs,
            SessionId = Sid,
            TurnId = Turn,
            ProviderId = "p1",
            ModelId = "m1",
            ActiveCardId = "card1",
            CardLocked = false,
            SetupComplete = true,
            AssistantText = "这是助手回复",
            BlocksJson = "[]",
            SummaryJson = "{\"s\":\"摘要\"}",
        };

    private int Count(string table, string col, object val)
    {
        using SqliteConnection c = _store.OpenConnection();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {col}=$v;";
        cmd.Parameters.AddWithValue("$v", val);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private int ScalarInt(string sql, string sid)
    {
        using SqliteConnection c = _store.OpenConnection();
        using SqliteCommand cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$s", sid);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Staging_ReadYourOwnWrites_Dedupe_AndCommitAtomic()
    {
        using var staging = new RoleplayTurnStaging(_store, Id("init"));
        Assert.True(staging.IsStagingEmpty);

        var upsert = new WorldbookUpsert
        {
            Key = "k1",
            Content = "v1",
            Enabled = true,
            ExpectedVersion = 0,
            CallId = "w1",
            TurnId = Turn,
        };
        WorldbookUpsertReceipt r1 = await staging.StageWorldbookUpsertAsync(upsert);
        WorldbookUpsertReceipt r2 = await staging.StageWorldbookUpsertAsync(upsert);
        Assert.Equal(r1.EntryId, r2.EntryId); // 同 callId 去重
        Assert.True(r1.Staged);
        Assert.False(staging.IsStagingEmpty);

        EventAppendReceipt er = await staging.StageEventAppendAsync(
            new EventAppend
            {
                Summary = "事件一",
                Tag = "t1",
                CallId = "e1",
                TurnId = Turn
            }
        );
        Assert.True(er.Staged);

        // read-your-own-writes：读视图含 staged 条目
        WorldbookQueryProjection wb = await staging.QueryWorldbookAsync(
            new WorldbookQuery { IncludeDisabled = true }
        );
        Assert.Contains(wb.Entries, e => e.EntryId == r1.EntryId && e.Staged && e.Key == "k1");
        EventQueryProjection ev = await staging.QueryEventsAsync(new EventQuery());
        Assert.Contains(ev.Events, e => e.Staged && e.Summary == "事件一");

        // 提交前：第二连接看不到 staged 写入
        Assert.Equal(0, Count("worldbook", "entry_id", r1.EntryId));
        Assert.Equal(0, Count("events", "event_id", er.EventId));

        await staging.CommitAsync(CommitInput());

        // 提交后：单事务五步全部可见
        Assert.Equal(1, Count("worldbook", "entry_id", r1.EntryId));
        Assert.Equal(1, Count("events", "event_id", er.EventId));
        Assert.Equal(1, Count("worldbook_change_log", "target_id", r1.EntryId));
        Assert.Equal(1, Count("turn_snapshot", "turn_id", Turn));
        Assert.Equal(
            1,
            ScalarInt("SELECT COUNT(*) FROM messages WHERE session_id=$s AND kind='summary'", Sid)
        );
        Assert.Equal(
            1,
            ScalarInt(
                "SELECT COUNT(*) FROM messages WHERE session_id=$s AND role='assistant' AND kind IS NULL",
                Sid
            )
        );
        Assert.Equal(
            1,
            ScalarInt(
                "SELECT COUNT(*) FROM session_config WHERE session_id=$s AND setup_complete=1",
                Sid
            )
        );
    }

    [Fact]
    public async Task ReplayCallId_IsIdempotent()
    {
        using (var first = new RoleplayTurnStaging(_store, Id("init")))
        {
            await first.StageEventAppendAsync(
                new EventAppend
                {
                    Summary = "事件一",
                    Tag = "t1",
                    CallId = "e1",
                    TurnId = Turn
                }
            );
            await first.CommitAsync(CommitInput());
        }

        // 重放同一 call_id（不同回合的重复投递）：仍按 origin_call_id 幂等，不产生重复 event。
        const string replayTurn = "turn_replay";
        var replayId = new RoleplayToolIdentity(RpWs, Sid, replayTurn, "replay");
        using var replay = new RoleplayTurnStaging(_store, replayId);
        await replay.StageEventAppendAsync(
            new EventAppend
            {
                Summary = "事件一",
                Tag = "t1",
                CallId = "e1",
                TurnId = replayTurn
            }
        );
        RoleplayTurnCommitInput replayInput = CommitInput() with { TurnId = replayTurn };
        await replay.CommitAsync(replayInput);

        Assert.Equal(
            1,
            ScalarInt(
                "SELECT COUNT(*) FROM events WHERE session_id=$s AND origin_call_id='e1'",
                Sid
            )
        );
    }

    [Fact]
    public async Task Discard_LeavesZeroWrites()
    {
        using var staging = new RoleplayTurnStaging(_store, Id("init"));
        WorldbookUpsertReceipt r = await staging.StageWorldbookUpsertAsync(
            new WorldbookUpsert
            {
                Key = "k",
                Content = "v",
                ExpectedVersion = 0,
                CallId = "w",
                TurnId = Turn
            }
        );
        staging.Discard();
        Assert.Equal(0, Count("worldbook", "entry_id", r.EntryId));
        Assert.Equal(0, Count("turn_snapshot", "turn_id", Turn));
        await Assert.ThrowsAsync<RoleplayDomainException>(
            () => staging.QueryEventsAsync(new EventQuery())
        );
    }

    [Fact]
    public async Task CrossSessionWrite_IsRejected()
    {
        string otherSid = "sess_other";
        string entryId;
        using (var a = new RoleplayTurnStaging(_store, Id("a")))
        {
            WorldbookUpsertReceipt rec = await a.StageWorldbookUpsertAsync(
                new WorldbookUpsert
                {
                    Key = "ka",
                    Content = "va",
                    ExpectedVersion = 0,
                    CallId = "aw",
                    TurnId = Turn
                }
            );
            entryId = rec.EntryId;
            await a.CommitAsync(CommitInput());
        }

        using var b = new RoleplayTurnStaging(_store, Id("b", otherSid));
        RoleplayDomainException ex = await Assert.ThrowsAsync<RoleplayDomainException>(
            () =>
                b.StageWorldbookUpsertAsync(
                    new WorldbookUpsert
                    {
                        EntryId = entryId,
                        Key = "kb",
                        Content = "vb",
                        ExpectedVersion = 1,
                        CallId = "bw",
                        TurnId = Turn,
                    }
                )
        );
        Assert.Equal(HaloErrorCodes.RoleplayCrossSessionWrite, ex.Code);
    }

    [Theory]
    [InlineData("Completed", true)]
    [InlineData("completed", true)]
    [InlineData("Truncated", false)]
    [InlineData("Completed:Truncated", false)]
    [InlineData("cancelled", false)]
    [InlineData("Failed", false)]
    [InlineData(null, false)]
    public void ShouldCommit_OnlyCompletedNonTruncated(string? status, bool expected)
    {
        Assert.Equal(expected, RoleplayTurnCommitter.ShouldCommit(status));
    }
}
