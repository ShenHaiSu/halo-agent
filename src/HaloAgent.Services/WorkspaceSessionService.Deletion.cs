using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;

namespace HaloAgent.Services;

public sealed partial class WorkspaceSessionService : IWorkspaceSessionService
{
    private static readonly TimeSpan WorkspaceExclusiveTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AppendLockTimeout = TimeSpan.FromSeconds(5);

    // 挂起删除（墓碑）续删闸门：同一时刻只允许一个 sweep 在途，与 append 锁无关、永不掐写。
    private readonly SemaphoreSlim _pendingDeletionSweepGate = new(1, 1);
    private int _pendingDeletionInFlight;

    /// <summary>
    /// 挂起删除：仅在会话级追加锁内落盘墓碑（DeletedAtUtc），不取消任何回合、不排队工作区独占门，
    /// 因此在途回合的共享租约与后续 append 不受影响；回合自然收尾后由 sweep 物理清树。
    /// 标记与 AppendSessionMessageAsync 的读-改-写共用同一把追加锁，墓碑不会被在途旧拷贝冲掉。
    /// </summary>
    public async Task<SessionDeletionResult> MarkSessionPendingDeletionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return DeletionFailure("INVALID_SESSION", "工作区 ID 与会话 ID 不能为空");

        string wsId = workspaceId.Trim();
        string rootId = sessionId.Trim();
        if (
            !SessionDirectoryDeletion.TryResolveWorkspaceDirectory(
                _sessionRepository.Storage,
                wsId,
                out _
            )
            || !SessionDirectoryDeletion.TryResolveSessionDirectory(
                _sessionRepository.Storage,
                wsId,
                rootId,
                out _
            )
        )
            return DeletionFailure("INVALID_SESSION", "工作区 ID 或会话 ID 路径不合法");

        try
        {
            // 整树收集（墓碑节点保留在索引中，收集不受墓碑过滤影响）。
            var sessions = await _sessionRepository
                .LoadSessionsIndexStrictAsync(wsId, ct)
                .ConfigureAwait(false);
            var tree = await CollectDeletionTreeAsync(wsId, rootId, sessions, ct)
                .ConfigureAwait(false);
            if (tree.RootMissing)
                return DeletionNotFound();
            if (tree.ErrorCode != null)
                return DeletionFailure(tree.ErrorCode, "会话树结构无效，未执行删除");

            var deletedAt = DateTime.UtcNow;
            foreach (SessionDeletionNode node in tree.Nodes)
            {
                var appendLock = GetSessionAppendLock(node.SessionId);
                await appendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var meta = await _sessionRepository
                        .LoadSessionMetaAsync(wsId, node.SessionId, ct)
                        .ConfigureAwait(false);
                    if (meta == null)
                    {
                        // meta 缺失（含已删后重试）按索引条目合成状态写回，避免整对象回写丢字段。
                        var indexed = sessions.FirstOrDefault(s =>
                            string.Equals(s.Id, node.SessionId, StringComparison.OrdinalIgnoreCase)
                        );
                        if (indexed == null)
                            continue;
                        meta = indexed;
                    }
                    if (meta.DeletedAtUtc != null)
                        continue;
                    meta.DeletedAtUtc = deletedAt;
                    meta.UpdatedAtUtc = deletedAt;
                    await _sessionRepository
                        .SaveSessionMetaAsync(wsId, meta, ct)
                        .ConfigureAwait(false);
                    await _sessionRepository
                        .MutateSessionsIndexAsync(
                            wsId,
                            list =>
                            {
                                int idx = list.FindIndex(s =>
                                    string.Equals(
                                        s.Id,
                                        node.SessionId,
                                        StringComparison.OrdinalIgnoreCase
                                    )
                                );
                                if (idx >= 0)
                                {
                                    list[idx].DeletedAtUtc = meta!.DeletedAtUtc;
                                    list[idx].UpdatedAtUtc = meta.UpdatedAtUtc;
                                }
                            },
                            ct
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    appendLock.Release();
                }
            }

            LogDeletion(
                $"workspaceId={wsId} root={rootId} stage=PendingDeletionMarked sessions={string.Join(",", tree.Nodes.Select(node => node.SessionId))}"
            );
            SchedulePendingDeletionSweep();
            return new SessionDeletionResult
            {
                Outcome = SessionDeletionOutcome.PendingDeletion,
                ErrorCode = "SESSION_DELETION_PENDING",
                DestructiveCommitCompleted = false,
                DeletedSessionIds = Array.Empty<string>(),
                ResidualSessionIds = tree.Nodes.Select(node => node.SessionId).ToList(),
                Database = SessionDeletionStage.NotRequested,
                Directories = SessionDeletionStage.NotRequested,
                Index = SessionDeletionStage.NotRequested,
            };
        }
        catch (OperationCanceledException)
        {
            return DeletionFailure("DELETE_CANCELLED", $"workspaceId={wsId} sessionId={rootId}");
        }
        catch (Exception ex)
        {
            return DeletionFailure(
                "SESSION_DELETE_ERROR",
                $"workspaceId={wsId} sessionId={rootId} stage=PendingDeletion exception={ex.GetType().Name}"
            );
        }
    }

    /// <summary>
    /// 扫描全部工作区的墓碑会话并物理清树（经 DeleteSessionTreeAsync 的既有链：先备份、单事务删 DB、再删目录与索引）。
    /// 供回合收尾调度与启动恢复调用；忙碌中的树跳过、由下一次 sweep 或启动恢复续删。幂等。
    /// </summary>
    public async Task<int> DeletePendingSessionsAsync(CancellationToken ct = default)
    {
        if (!await _pendingDeletionSweepGate.WaitAsync(0, ct).ConfigureAwait(false))
            return 0;
        try
        {
            int deleted = 0;
            foreach (
                var workspace in await _sessionRepository
                    .LoadWorkspacesIndexAsync(ct)
                    .ConfigureAwait(false)
            )
            {
                List<SessionMetadata> sessions;
                try
                {
                    sessions = await _sessionRepository
                        .LoadSessionsIndexStrictAsync(workspace.Id, ct)
                        .ConfigureAwait(false);
                }
                catch
                {
                    continue;
                }
                var roots = sessions
                    .Where(s => s.DeletedAtUtc != null)
                    .Where(s => string.IsNullOrWhiteSpace(s.ParentSessionId))
                    .Select(s => s.Id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (string rootId in roots)
                {
                    var result = await DeleteSessionTreeAsync(workspace.Id, rootId, ct)
                        .ConfigureAwait(false);
                    if (result.Outcome == SessionDeletionOutcome.Deleted)
                        deleted++;
                    else if (result.Outcome == SessionDeletionOutcome.PendingDeletion)
                    {
                        // 仍有回合在途：保留墓碑，等待收尾后下一次 sweep（或启动恢复）续删。
                    }
                    else
                    {
                        LogDeletion(
                            $"workspaceId={workspace.Id} root={rootId} stage=PendingDeletionSweep outcome={result.Outcome} code={result.ErrorCode}"
                        );
                    }
                }
            }
            return deleted;
        }
        finally
        {
            _pendingDeletionSweepGate.Release();
        }
    }

    private void SchedulePendingDeletionSweep()
    {
        if (Interlocked.Exchange(ref _pendingDeletionInFlight, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await DeletePendingSessionsAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[SessionDeletion] pending sweep failed exception=" + ex.GetType().Name
                    );
                }
                catch
                {
                    // 日志失败不得改变删除阶段结果。
                }
            }
            finally
            {
                Volatile.Write(ref _pendingDeletionInFlight, 0);
            }
        });
    }

    public async Task<SessionDeletionResult> DeleteSessionTreeAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default,
        Action<string>? cancelSessionTree = null
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return DeletionFailure("INVALID_SESSION", "工作区 ID 与会话 ID 不能为空");

        string wsId = workspaceId.Trim();
        string rootId = sessionId.Trim();
        if (
            !SessionDirectoryDeletion.TryResolveWorkspaceDirectory(
                _sessionRepository.Storage,
                wsId,
                out _
            )
            || !SessionDirectoryDeletion.TryResolveSessionDirectory(
                _sessionRepository.Storage,
                wsId,
                rootId,
                out _
            )
        )
            return DeletionFailure("INVALID_SESSION", "工作区 ID 或会话 ID 路径不合法");
        try
        {
            var initialSessions = await _sessionRepository
                .LoadSessionsIndexStrictAsync(wsId, ct)
                .ConfigureAwait(false);
            var tree = await CollectDeletionTreeAsync(wsId, rootId, initialSessions, ct)
                .ConfigureAwait(false);
            if (tree.RootMissing)
                return DeletionNotFound();
            if (tree.ErrorCode != null)
                return DeletionFailure(tree.ErrorCode, "会话树结构无效，未执行删除");

            // 已墓碑（挂起删除在途）：回合租约仍在则直接回 PendingDeletion 等收尾；
            // 租约已释放（sweep/启动恢复续删）则继续走既有物理删链，不在此短路。
            bool rootTombstoned = initialSessions.Any(s =>
                string.Equals(s.Id, rootId, StringComparison.OrdinalIgnoreCase)
                && s.DeletedAtUtc != null
            );
            if (rootTombstoned && _operationCoordinator.IsHeld(wsId, rootId))
            {
                SchedulePendingDeletionSweep();
                return PendingDeletionResult(tree);
            }

            using var workspaceLease = await _lifecycleGate
                .TryAcquireExclusiveAsync(wsId, WorkspaceExclusiveTimeout, ct)
                .ConfigureAwait(false);
            if (workspaceLease == null)
                return DeletionFailure("WORKSPACE_BUSY", $"workspaceId={wsId} stage=WorkspaceGate");

            // 独占门取得后重新收集，纳入等待期间合法创建的子会话。
            var finalSessions = await _sessionRepository
                .LoadSessionsIndexStrictAsync(wsId, ct)
                .ConfigureAwait(false);
            tree = await CollectDeletionTreeAsync(wsId, rootId, finalSessions, ct)
                .ConfigureAwait(false);
            if (tree.RootMissing)
                return DeletionNotFound();
            if (tree.ErrorCode != null)
                return DeletionFailure(tree.ErrorCode, "会话树结构无效，未执行删除");

            string? busyCode = FindBusyCode(wsId, tree.Nodes, finalSessions);
            if (busyCode != null)
            {
                // 忙碌时若根已墓碑 → 挂起等待回合收尾（不取消、不失败）；未墓碑保持原失败语义。
                if (
                    finalSessions.Any(s =>
                        string.Equals(s.Id, rootId, StringComparison.OrdinalIgnoreCase)
                        && s.DeletedAtUtc != null
                    )
                )
                {
                    SchedulePendingDeletionSweep();
                    return PendingDeletionResult(tree);
                }
                return DeletionFailure(
                    busyCode,
                    $"workspaceId={wsId} stage=BusyCheck sessions={string.Join(",", tree.Nodes.Select(node => node.SessionId))}"
                );
            }
            // 忙碌检查通过后才掐子代理：不再在独占门排队期取消，避免不可回滚的先掐后查。
            try
            {
                (cancelSessionTree ?? _cancelSessionTree)?.Invoke(rootId);
            }
            catch (Exception ex)
            {
                return DeletionFailure(
                    "CANCEL_FAILED",
                    $"workspaceId={wsId} sessionId={rootId} stage=Cancel exception={ex.GetType().Name}"
                );
            }
            if (
                !_operationCoordinator.TryAcquireBatch(
                    wsId,
                    tree.Nodes.Select(node => node.SessionId),
                    SessionOperationKind.History,
                    out var batchLease
                )
            )
            {
                busyCode = FindHolderCode(wsId, tree.Nodes);
                return DeletionFailure(
                    busyCode ?? "SESSION_BUSY",
                    $"workspaceId={wsId} stage=SessionLocks"
                );
            }

            using (batchLease)
            {
                var appendLocks = new List<SemaphoreSlim>();
                try
                {
                    using var appendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    appendTimeout.CancelAfter(AppendLockTimeout);
                    foreach (SessionDeletionNode node in tree.Nodes)
                    {
                        var appendLock = GetSessionAppendLock(node.SessionId);
                        await appendLock.WaitAsync(appendTimeout.Token).ConfigureAwait(false);
                        appendLocks.Add(appendLock);
                    }
                }
                catch (OperationCanceledException)
                {
                    ReleaseAppendLocks(appendLocks);
                    return DeletionFailure(
                        ct.IsCancellationRequested ? "DELETE_CANCELLED" : "SESSION_BUSY",
                        $"workspaceId={wsId} stage=AppendLocks"
                    );
                }

                try
                {
                    WorkspaceBackupInfo backup;
                    try
                    {
                        backup = await new WorkspaceSessionStore(_sessionRepository.Storage)
                            .BackupWorkspaceAsync(wsId, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        return DeletionFailure(
                            "BACKUP_FAILED",
                            $"workspaceId={wsId} stage=Backup exception={ex.GetType().Name}",
                            tree.Nodes.Select(node => node.SessionId).ToList()
                        );
                    }

                    string backupFileName = Path.GetFileName(backup.BackupPath);
                    var storageResult = await _sessionRepository
                        .DeleteSessionTreeAsync(wsId, tree.Nodes, ct)
                        .ConfigureAwait(false);
                    var deletedIds = tree.Nodes.Select(node => node.SessionId).ToList();
                    if (!storageResult.DatabaseCommitted)
                    {
                        return new SessionDeletionResult
                        {
                            Outcome = SessionDeletionOutcome.Failed,
                            ErrorCode = storageResult.ErrorCode ?? "SESSION_DATABASE_DELETE_FAILED",
                            DestructiveCommitCompleted = false,
                            BackupFileName = backupFileName,
                            DeletedSessionIds = Array.Empty<string>(),
                            ResidualSessionIds = deletedIds,
                            Database = SessionDeletionStage.Failed,
                            Directories = SessionDeletionStage.NotRequested,
                            Index = SessionDeletionStage.NotRequested,
                            Warnings = storageResult.Warnings,
                        };
                    }

                    bool partial =
                        storageResult.Directories != SessionDeletionStage.Completed
                        || storageResult.Index != SessionDeletionStage.Completed
                        || storageResult.ResidualSessionIds.Count > 0;
                    LogDeletion(
                        $"workspaceId={wsId} root={rootId} sessions={string.Join(",", deletedIds)} outcome={(partial ? "partial" : "deleted")} backup={backupFileName}"
                    );
                    return new SessionDeletionResult
                    {
                        Outcome = partial
                            ? SessionDeletionOutcome.Partial
                            : SessionDeletionOutcome.Deleted,
                        ErrorCode = partial ? "SESSION_DELETION_PARTIAL" : null,
                        DestructiveCommitCompleted = true,
                        BackupFileName = backupFileName,
                        DeletedSessionIds = deletedIds,
                        ResidualSessionIds = storageResult.ResidualSessionIds,
                        Database = SessionDeletionStage.Completed,
                        Directories = storageResult.Directories,
                        Index = storageResult.Index,
                        Warnings = storageResult.Warnings,
                    };
                }
                finally
                {
                    ReleaseAppendLocks(appendLocks);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return DeletionFailure("DELETE_CANCELLED", $"workspaceId={wsId} sessionId={rootId}");
        }
        catch (Exception ex)
        {
            return DeletionFailure(
                "SESSION_DELETE_ERROR",
                $"workspaceId={wsId} sessionId={rootId} exception={ex.GetType().Name}"
            );
        }
    }

    private static SessionDeletionResult PendingDeletionResult(SessionDeletionTreeResult tree) =>
        new()
        {
            Outcome = SessionDeletionOutcome.PendingDeletion,
            ErrorCode = "SESSION_DELETION_PENDING",
            DestructiveCommitCompleted = false,
            DeletedSessionIds = Array.Empty<string>(),
            ResidualSessionIds = tree.Nodes.Select(node => node.SessionId).ToList(),
            Database = SessionDeletionStage.NotRequested,
            Directories = SessionDeletionStage.NotRequested,
            Index = SessionDeletionStage.NotRequested,
        };

    private async Task<SessionDeletionTreeResult> CollectDeletionTreeAsync(
        string workspaceId,
        string rootId,
        IReadOnlyList<SessionMetadata> sessions,
        CancellationToken ct
    )
    {
        var tree = SessionDeletionTree.Collect(rootId, sessions);
        if (!tree.RootMissing)
            return tree;

        // 目录阶段失败后索引可能已移除；按残留 ID 重试时仍允许清理磁盘残留。
        var rootMeta = await _sessionRepository
            .LoadSessionMetaAsync(workspaceId, rootId, ct)
            .ConfigureAwait(false);
        bool directoryExists = Directory.Exists(
            _sessionRepository.GetSessionDirectory(workspaceId, rootId)
        );
        bool orphanedChildren = sessions.Any(session =>
            string.Equals(session.ParentSessionId, rootId, StringComparison.OrdinalIgnoreCase)
        );
        if (rootMeta == null && !directoryExists && !orphanedChildren)
            return tree;

        var candidates = sessions.ToList();
        if (
            !candidates.Any(session =>
                string.Equals(session.Id, rootId, StringComparison.OrdinalIgnoreCase)
            )
        )
            candidates.Insert(0, new SessionMetadata { Id = rootId });
        return SessionDeletionTree.Collect(rootId, candidates);
    }

    private string? FindBusyCode(
        string workspaceId,
        IReadOnlyList<SessionDeletionNode> nodes,
        IReadOnlyList<SessionMetadata> sessions
    )
    {
        var targetIds = new HashSet<string>(
            nodes.Select(node => node.SessionId),
            StringComparer.OrdinalIgnoreCase
        );
        if (
            sessions.Any(session =>
                targetIds.Contains(session.Id)
                && string.Equals(session.SubStatus, "running", StringComparison.OrdinalIgnoreCase)
            )
        )
            return "SESSION_BUSY";
        return FindHolderCode(workspaceId, nodes);
    }

    private string? FindHolderCode(string workspaceId, IReadOnlyList<SessionDeletionNode> nodes)
    {
        bool anyHeld = false;
        bool historyHeld = false;
        foreach (SessionDeletionNode node in nodes)
        {
            if (!_operationCoordinator.IsHeld(workspaceId, node.SessionId))
                continue;
            anyHeld = true;
            if (
                _operationCoordinator.TryGetHolderKind(workspaceId, node.SessionId, out var kind)
                && kind == SessionOperationKind.History
            )
                historyHeld = true;
        }
        if (!anyHeld)
            return null;
        return historyHeld ? "HISTORY_OPERATION_IN_PROGRESS" : "SESSION_BUSY";
    }

    private static void ReleaseAppendLocks(IEnumerable<SemaphoreSlim> locks)
    {
        foreach (SemaphoreSlim appendLock in locks)
            appendLock.Release();
    }

    private static SessionDeletionResult DeletionNotFound() =>
        new()
        {
            Outcome = SessionDeletionOutcome.NotFound,
            ErrorCode = "SESSION_NOT_FOUND",
            DestructiveCommitCompleted = false,
            Database = SessionDeletionStage.NotRequested,
            Directories = SessionDeletionStage.NotRequested,
            Index = SessionDeletionStage.NotRequested,
        };

    private static SessionDeletionResult DeletionFailure(
        string code,
        string? warning = null,
        IReadOnlyList<string>? residualIds = null
    )
    {
        if (!string.IsNullOrWhiteSpace(warning))
            LogDeletion(warning);
        return new SessionDeletionResult
        {
            Outcome = SessionDeletionOutcome.Failed,
            ErrorCode = code,
            DestructiveCommitCompleted = false,
            ResidualSessionIds = residualIds ?? Array.Empty<string>(),
            Database = SessionDeletionStage.NotRequested,
            Directories = SessionDeletionStage.NotRequested,
            Index = SessionDeletionStage.NotRequested,
            Warnings = warning == null ? Array.Empty<string>() : new[] { warning },
        };
    }

    private static void LogDeletion(string message)
    {
        try
        {
            HaloLogger.App.Info("[SessionDeletion] " + message);
        }
        catch
        {
            // 日志失败不得改变删除阶段结果。
        }
    }
}
