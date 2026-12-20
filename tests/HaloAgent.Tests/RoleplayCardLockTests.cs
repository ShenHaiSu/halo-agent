#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services.Roleplay;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 角色卡锁定验收：首条消息原子置位、并发双发只锁一次、取消/失败不落锁、
/// ready 换卡与 locked 拒换、人格锁定拒写而元数据独立可编辑。
/// 只用临时数据根，不触碰任何存量工作区库。
/// </summary>
public sealed class RoleplayCardLockTests : IDisposable
{
    private const string RpWs = "rp_20261220_cardlock001";
    private const string Sid = "sess_card_lock";
    private const string Turn = "turn_card_lock";
    private const string CardId = "card_lock_target";

    private readonly string _root;
    private readonly StoragePathManager _storage;
    private readonly RoleplayStorageRoot _rpRoot;
    private readonly RoleplayStorage _store;

    public RoleplayCardLockTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpCardLock_" + tag);
        Directory.CreateDirectory(_root);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_root, "boot.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _rpRoot = new RoleplayStorageRoot(_storage);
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

    private void InsertUserMessage(string id)
    {
        using SqliteConnection conn = _store.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO messages(session_id, seq, id, role, content, created_utc)"
            + " VALUES($sid, (SELECT COALESCE(MAX(seq),0)+1 FROM messages WHERE session_id=$sid),"
            + " $id, 'user', $content, $utc);";
        cmd.Parameters.AddWithValue("$sid", Sid);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$content", "首条消息");
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    private void InsertCard(string description)
    {
        using SqliteConnection conn = _store.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT OR REPLACE INTO cards(card_id, name, description, imported_utc)"
            + " VALUES($id, '角色卡', $desc, $utc);";
        cmd.Parameters.AddWithValue("$id", CardId);
        cmd.Parameters.AddWithValue("$desc", description);
        cmd.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    private int CountUserMessages()
    {
        using SqliteConnection conn = _store.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id=$sid AND role='user';";
        cmd.Parameters.AddWithValue("$sid", Sid);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private string? ReadCardDescription()
    {
        using SqliteConnection conn = _store.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT description FROM cards WHERE card_id=$id;";
        cmd.Parameters.AddWithValue("$id", CardId);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    private string? ReadConfigColumn(string column)
    {
        // column 仅来自本测试内的常量调用，白名单拼接避免注入。
        using SqliteConnection conn = _store.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {column} FROM session_config WHERE session_id=$sid;";
        cmd.Parameters.AddWithValue("$sid", Sid);
        object? value = cmd.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    [Fact(DisplayName = "首条消息原子锁卡：同一 per-session 写锁内可读到已落消息与已锁状态")]
    public async Task FirstMessage_AtomicLock_ReadBackInsideSameLease()
    {
        await _store.EnsureSessionConfigAsync(Sid, CardId, setupComplete: true);
        InsertUserMessage("msg-first");

        using IDisposable lease = await RoleplayCardLock.AcquireSessionLeaseAsync(RpWs, Sid);
        CardLockResult result = await RoleplayCardLock.lockCardOnFirstMessage(
            _rpRoot,
            RpWs,
            Sid,
            Turn,
            CardId
        );

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((int?)1, await _store.ReadCardLockedAsync(Sid));
        Assert.Equal(1, CountUserMessages());
    }

    [Fact(DisplayName = "并发双发只有一条成功：只落一条消息、只锁一次，其余按 CARD_LOCKED 拒绝")]
    public async Task ConcurrentFirstMessages_OnlyOneSucceeds()
    {
        await _store.EnsureSessionConfigAsync(Sid, CardId, setupComplete: true);
        int appendCount = 0;

        Task<CardLockResult>[] attempts = Enumerable
            .Range(0, 4)
            .Select(_ =>
                RoleplayCardLock.AppendFirstUserMessageAndLockAsync(
                    _rpRoot,
                    RpWs,
                    Sid,
                    Turn,
                    () =>
                    {
                        Interlocked.Increment(ref appendCount);
                        return Task.CompletedTask;
                    }
                )
            )
            .ToArray();

        CardLockResult[] results = await Task.WhenAll(attempts);
        Assert.Equal(1, results.Count(r => r.Success));
        Assert.All(
            results.Where(r => !r.Success),
            r => Assert.Equal(HaloErrorCodes.RoleplayCardLocked, r.ErrorCode)
        );
        Assert.Equal(1, appendCount);
        Assert.Equal((int?)1, await _store.ReadCardLockedAsync(Sid));
    }

    [Fact(DisplayName = "取消不落锁且可重试；失败/取消/截断均不提交")]
    public async Task CancelledTurn_DoesNotLock_AndCanRetry()
    {
        await _store.EnsureSessionConfigAsync(Sid, CardId, setupComplete: true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () =>
                RoleplayCardLock.lockCardOnFirstMessage(_rpRoot, RpWs, Sid, Turn, CardId, cts.Token)
        );
        Assert.Equal((int?)0, await _store.ReadCardLockedAsync(Sid));

        Assert.False(RoleplayTurnCommitter.ShouldCommit("Failed"));
        Assert.False(RoleplayTurnCommitter.ShouldCommit("Cancelled"));
        Assert.False(RoleplayTurnCommitter.ShouldCommit("Truncated"));
        Assert.True(RoleplayTurnCommitter.ShouldCommit("Completed"));

        CardLockResult retry = await RoleplayCardLock.lockCardOnFirstMessage(
            _rpRoot,
            RpWs,
            Sid,
            Turn,
            CardId
        );
        Assert.True(retry.Success, retry.ErrorMessage);
        Assert.Equal((int?)1, await _store.ReadCardLockedAsync(Sid));
    }

    [Fact(DisplayName = "取消的首条序列：既不落消息也不锁卡")]
    public async Task CancelledAppendSequence_DoesNotAppendOrLock()
    {
        await _store.EnsureSessionConfigAsync(Sid, CardId, setupComplete: true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int appendCount = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () =>
                RoleplayCardLock.AppendFirstUserMessageAndLockAsync(
                    _rpRoot,
                    RpWs,
                    Sid,
                    Turn,
                    () =>
                    {
                        Interlocked.Increment(ref appendCount);
                        return Task.CompletedTask;
                    },
                    cts.Token
                )
        );
        Assert.Equal(0, appendCount);
        Assert.Equal((int?)0, await _store.ReadCardLockedAsync(Sid));
    }

    [Fact(DisplayName = "ready 换卡成功；locked 后条件更新 0 行拒 ROLEPLAY_CARD_LOCKED 且卡不变")]
    public async Task ChangeActiveCard_ReadySucceeds_LockedRejected()
    {
        await _store.EnsureSessionConfigAsync(Sid, "card-old", setupComplete: true);

        CardLockResult ready = await RoleplayCardLock.ChangeActiveCardAsync(
            _rpRoot,
            RpWs,
            Sid,
            "card-new"
        );
        Assert.True(ready.Success, ready.ErrorMessage);
        Assert.Equal("card-new", await _store.ReadActiveCardIdAsync(Sid));

        CardLockResult locked = await RoleplayCardLock.lockCardOnFirstMessage(
            _rpRoot,
            RpWs,
            Sid,
            Turn,
            "card-new"
        );
        Assert.True(locked.Success, locked.ErrorMessage);

        CardLockResult denied = await RoleplayCardLock.ChangeActiveCardAsync(
            _rpRoot,
            RpWs,
            Sid,
            "card-other"
        );
        Assert.False(denied.Success);
        Assert.Equal(HaloErrorCodes.RoleplayCardLocked, denied.ErrorCode);
        Assert.Equal("card-new", await _store.ReadActiveCardIdAsync(Sid));
    }

    [Fact(DisplayName = "锁定后人格字段拒写而元数据可编辑：cards 行未变、元数据只落 session_config")]
    public async Task Locked_PersonalityRejected_MetadataEditable_CardsRowUnchanged()
    {
        await _store.EnsureSessionConfigAsync(Sid, CardId, setupComplete: true);
        InsertCard("ready 描述");

        CardLockResult readyWrite = await RoleplayCardLock.WritePersonalityFieldsAsync(
            _rpRoot,
            RpWs,
            Sid,
            CardId,
            new RoleplayPersonalityFields { Description = "ready 描述" }
        );
        Assert.True(readyWrite.Success, readyWrite.ErrorMessage);
        Assert.Equal("ready 描述", ReadCardDescription());

        CardLockResult locked = await RoleplayCardLock.lockCardOnFirstMessage(
            _rpRoot,
            RpWs,
            Sid,
            Turn,
            CardId
        );
        Assert.True(locked.Success, locked.ErrorMessage);

        CardLockResult denied = await RoleplayCardLock.WritePersonalityFieldsAsync(
            _rpRoot,
            RpWs,
            Sid,
            CardId,
            new RoleplayPersonalityFields { Description = "篡改描述" }
        );
        Assert.False(denied.Success);
        Assert.Equal(HaloErrorCodes.RoleplayFieldNotWritable, denied.ErrorCode);
        Assert.Equal("ready 描述", ReadCardDescription());

        CardLockResult metadata = await RoleplayCardLock.WriteCardMetadataAsync(
            _rpRoot,
            RpWs,
            Sid,
            new RoleplayCardMetadata
            {
                CardDisplayName = "新展示名",
                CardAvatarRef = "avatar-ref",
                CardTagsJson = "[\"tag1\"]",
                CardNote = "备注",
            }
        );
        Assert.True(metadata.Success, metadata.ErrorMessage);
        Assert.Equal("新展示名", ReadConfigColumn("card_display_name"));
        Assert.Equal("avatar-ref", ReadConfigColumn("card_avatar_ref"));
        Assert.Equal("[\"tag1\"]", ReadConfigColumn("card_tags_json"));
        Assert.Equal("备注", ReadConfigColumn("card_note"));
        Assert.Equal("ready 描述", ReadCardDescription());
    }
}
