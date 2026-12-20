using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Infrastructure.Storage;

namespace HaloAgent.Services.Roleplay;

/// <summary>卡锁定时点：首条 user 消息发送成功那一刻。</summary>
public static class CardLockPoint
{
    public const string FirstUserMessage = "FirstUserMessage";
}

/// <summary>卡锁定/字段写结果：失败时携带已冻结的结构化错误码。</summary>
public sealed record CardLockResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    public static CardLockResult Ok() => new() { Success = true };

    public static CardLockResult Fail(string code, string message) =>
        new()
        {
            Success = false,
            ErrorCode = code,
            ErrorMessage = message
        };
}

/// <summary>
/// 角色卡锁定服务：首条消息原子置位、换卡条件更新、人格字段锁定拒写、元数据独立字段可编辑。
/// 消息落盘（工作区会话库）与锁卡（roleplay 独立库）物理不同库，故以 per-session 写锁保证
/// 「首条判定 + 落消息 + 锁卡」的原子语义，不伪造跨库事务。
/// </summary>
public sealed class RoleplayCardLock
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SessionGates =
        new(StringComparer.Ordinal);

    private static string GateKey(string spaceInstanceId, string sessionId) =>
        spaceInstanceId + "\u001f" + sessionId;

    /// <summary>
    /// 获取 per-session 写锁租约：调用方从首条判定前持有到锁卡写回后释放。
    /// 用完后必须 Dispose 释放，取消时由 WaitAsync 抛出，不产生半持有状态。
    /// </summary>
    public static async Task<IDisposable> AcquireSessionLeaseAsync(
        string spaceInstanceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        SemaphoreSlim gate = SessionGates.GetOrAdd(
            GateKey(spaceInstanceId, sessionId),
            _ => new SemaphoreSlim(1, 1)
        );
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new SessionLease(gate);
    }

    /// <summary>
    /// 首条消息原子锁卡：仅 card_locked=0 时置 1，0 行视为已锁/并发失败 → ROLEPLAY_CARD_LOCKED。
    /// turnId / activeCardId 随调用链透传用于审计对齐，锁卡本身只改 card_locked，不改 active_card_id。
    /// </summary>
    public static async Task<CardLockResult> lockCardOnFirstMessage(
        RoleplayStorageRoot root,
        string spaceInstanceId,
        string sessionId,
        string? turnId,
        string? activeCardId,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        _ = turnId;
        _ = activeCardId;
        var storage = new RoleplayStorage(root, spaceInstanceId);
        int rows = await storage
            .TryLockCardAsync(sessionId, turnId, activeCardId, ct)
            .ConfigureAwait(false);
        return rows > 0
            ? CardLockResult.Ok()
            : CardLockResult.Fail(HaloErrorCodes.RoleplayCardLocked, "角色卡已锁定或会话配置不存在，无法再次锁卡");
    }

    /// <summary>
    /// 首条消息专用原子序列：在 per-session 写锁内完成「首条判定 → 落消息 → 锁卡」。
    /// 已锁时直接返回 ROLEPLAY_CARD_LOCKED 且不调用落消息委托，保证并发双发只落一条消息、只锁一次。
    /// </summary>
    public static async Task<CardLockResult> AppendFirstUserMessageAndLockAsync(
        RoleplayStorageRoot root,
        string spaceInstanceId,
        string sessionId,
        string? turnId,
        Func<Task> appendUserMessage,
        CancellationToken ct = default
    )
    {
        if (appendUserMessage == null)
        {
            throw new ArgumentNullException(nameof(appendUserMessage));
        }

        ct.ThrowIfCancellationRequested();
        using IDisposable lease = await AcquireSessionLeaseAsync(spaceInstanceId, sessionId, ct)
            .ConfigureAwait(false);
        var storage = new RoleplayStorage(root, spaceInstanceId);
        int? locked = await storage.ReadCardLockedAsync(sessionId, ct).ConfigureAwait(false);
        if (locked == 1)
        {
            return CardLockResult.Fail(HaloErrorCodes.RoleplayCardLocked, "角色卡已锁定，拒绝重复首条消息");
        }

        ct.ThrowIfCancellationRequested();
        await appendUserMessage().ConfigureAwait(false);
        return await lockCardOnFirstMessage(root, spaceInstanceId, sessionId, turnId, null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>换卡 / 改 active_card_id：仅未锁时原子条件更新，0 行 → ROLEPLAY_CARD_LOCKED。</summary>
    public static async Task<CardLockResult> ChangeActiveCardAsync(
        RoleplayStorageRoot root,
        string spaceInstanceId,
        string sessionId,
        string newActiveCardId,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        var storage = new RoleplayStorage(root, spaceInstanceId);
        int rows = await storage
            .TryChangeActiveCardAsync(sessionId, newActiveCardId, ct)
            .ConfigureAwait(false);
        return rows > 0
            ? CardLockResult.Ok()
            : CardLockResult.Fail(HaloErrorCodes.RoleplayCardLocked, "角色卡已锁定，无法更换角色卡");
    }

    /// <summary>
    /// 人格字段写：card_locked=1 后一律拒 ROLEPLAY_FIELD_NOT_WRITABLE（后端为真相源）。
    /// 门面以单条原子条件 UPDATE 判定并写卡基线，杜绝先读后写；0 行时回读锁定态区分错误码。
    /// </summary>
    public static async Task<CardLockResult> WritePersonalityFieldsAsync(
        RoleplayStorageRoot root,
        string spaceInstanceId,
        string sessionId,
        string cardId,
        RoleplayPersonalityFields fields,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        var storage = new RoleplayStorage(root, spaceInstanceId);
        int rows = await storage
            .WritePersonalityFieldsAsync(sessionId, cardId, fields, ct)
            .ConfigureAwait(false);
        if (rows > 0)
        {
            return CardLockResult.Ok();
        }

        int? locked = await storage.ReadCardLockedAsync(sessionId, ct).ConfigureAwait(false);
        return locked == 1
            ? CardLockResult.Fail(
                HaloErrorCodes.RoleplayFieldNotWritable,
                "角色卡已锁定，人格字段不可修改（元数据仍可编辑）"
            )
            : CardLockResult.Fail(HaloErrorCodes.NotFound, "角色卡或会话配置不存在");
    }

    /// <summary>元数据字段写：落 session_config 独立字段，锁定后仍可编辑，不改 cards 行、不进 prompt。</summary>
    public static async Task<CardLockResult> WriteCardMetadataAsync(
        RoleplayStorageRoot root,
        string spaceInstanceId,
        string sessionId,
        RoleplayCardMetadata metadata,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        var storage = new RoleplayStorage(root, spaceInstanceId);
        int rows = await storage
            .WriteCardMetadataAsync(sessionId, metadata, ct)
            .ConfigureAwait(false);
        return rows > 0
            ? CardLockResult.Ok()
            : CardLockResult.Fail(HaloErrorCodes.NotFound, "会话配置不存在，无法写入元数据");
    }

    private sealed class SessionLease : IDisposable
    {
        private SemaphoreSlim? _gate;

        public SessionLease(SemaphoreSlim gate) => _gate = gate;

        public void Dispose()
        {
            SemaphoreSlim? gate = Interlocked.Exchange(ref _gate, null);
            gate?.Release();
        }
    }
}
