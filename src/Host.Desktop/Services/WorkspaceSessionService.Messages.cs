using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Network;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.LlmGateway.Models;

namespace Host.Desktop.Services;

public sealed partial class WorkspaceSessionService : IWorkspaceSessionService
{
    public async Task<bool> AppendSessionMessageAsync(
        string workspaceId,
        string sessionId,
        UnifiedChatMessage message,
        CancellationToken ct = default
    )
    {
        if (message == null)
            throw new ArgumentNullException(nameof(message));

        using var workspaceLease =
            TryAcquireWorkspaceSharedLease(workspaceId)
            ?? throw new InvalidOperationException("WORKSPACE_BUSY");
        var appendLock = _sessionAppendLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await appendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 1. 追加写至工作区单库
            await _sessionRepository
                .AppendMessageAsync(workspaceId, sessionId, message, ct)
                .ConfigureAwait(false);

            // 2. 更新会话元数据
            var meta = await _sessionRepository
                .LoadSessionMetaAsync(workspaceId, sessionId, ct)
                .ConfigureAwait(false);
            if (meta == null)
            {
                meta = new SessionMetadata
                {
                    Id = sessionId,
                    WorkspaceId = workspaceId,
                    SessionHash = HeaderVariableResolver.ComputeDeterministicHash16(
                        $"{workspaceId}:{sessionId}"
                    ),
                    CreatedAtUtc = DateTime.UtcNow
                };
            }

            meta.MessageCount++;
            // need04-05：IN/缓存快照语义（有精确值则覆盖），OUT 为增量可加
            if (message.InputTokens.HasValue && message.InputTokens.Value > 0)
                meta.TotalInputTokens = message.InputTokens.Value;
            else
                meta.TotalInputTokens += TokenBudgetService.EstimateMessageTokens(message);
            if (message.OutputTokens.HasValue)
                meta.TotalOutputTokens += message.OutputTokens.Value;
            if (message.CachedTokens.HasValue && message.CachedTokens.Value > 0)
                meta.TotalCachedTokens = message.CachedTokens.Value;
            // need05-01：Σ账单累计（每次 usage 到账累加；user/tool 估算分支不碰 Cumulative；compact 重写保留，clear 清零）
            if (message.InputTokens.HasValue && message.InputTokens.Value > 0)
                meta.CumulativePromptTokens += message.InputTokens.Value;
            if (message.OutputTokens.HasValue && message.OutputTokens.Value > 0)
                meta.CumulativeCompletionTokens += message.OutputTokens.Value;
            meta.UpdatedAtUtc = DateTime.UtcNow;

            // need03-03 T1：首条 user 且未冻结时取第一句话前 5 字（与前端 instantTitleFromUserText 同语义，surrogate 安全）
            // need13：子会话标题已锁定（sub: label），跳过自动精炼
            // P007: placeholder-stub-kind-guard
            if (
                !string.Equals(message.Kind, MessageKind.CompactStub, StringComparison.Ordinal)
                && !string.Equals(meta.AgentRole, "sub", StringComparison.OrdinalIgnoreCase)
                && string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
                && !meta.TitleLocked
                && (
                    string.IsNullOrWhiteSpace(meta.Title)
                    || meta.Title == "新建会话"
                    || meta.Title == "初始会话"
                )
            )
            {
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    // need22-B02：技能标记不参与标题生成（否则标题会变成 "[[sk"）
                    string titleSource = SkillActivationExpander.StripMarkers(message.Content);
                    var trimmed = titleSource.Trim();
                    var firstLine =
                        trimmed
                            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault() ?? trimmed;
                    var firstSentence =
                        firstLine
                            .Split(
                                new[] { '。', '！', '？', '!', '?', ';', '；' },
                                StringSplitOptions.RemoveEmptyEntries
                            )
                            .FirstOrDefault()
                            ?.Trim() ?? firstLine.Trim();
                    var compact = new string(
                        firstSentence.Where(c => !char.IsWhiteSpace(c)).ToArray()
                    );
                    var elements = System.Globalization.StringInfo.ParseCombiningCharacters(
                        compact
                    );
                    int take = Math.Min(5, elements.Length);
                    var candidate =
                        take <= 0
                            ? string.Empty
                            : compact.Substring(
                                elements[0],
                                (take == elements.Length ? compact.Length : elements[take])
                                    - elements[0]
                            );
                    if (!string.IsNullOrEmpty(candidate))
                    {
                        meta.Title = candidate;
                    }
                }
            }

            await RefreshMetaIndexAsync(workspaceId, sessionId, meta, ct).ConfigureAwait(false);

            return true;
        }
        finally
        {
            appendLock.Release();
        }
    }

    /// <summary>
    /// need05-03：Append 后半段“存 meta+刷 index”抽取，供压缩重写复用（纯搬代码，不改语义）。
    /// 注意：调用方须已持有会话级互斥（Append 持 _sessionAppendLocks[sessionId]，压缩持同一把锁）。
    /// </summary>
    internal async Task RefreshMetaIndexAsync(
        string workspaceId,
        string sessionId,
        SessionMetadata meta,
        CancellationToken ct = default
    )
    {
        await _sessionRepository.SaveSessionMetaAsync(workspaceId, meta, ct).ConfigureAwait(false);

        // 同步更新 sessions-index.json（读-改-写在同一把工作区锁内完成）
        await _sessionRepository
            .MutateSessionsIndexAsync(
                workspaceId,
                sessions =>
                {
                    int idx = sessions.FindIndex(s =>
                        string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (idx >= 0)
                    {
                        sessions[idx] = meta;
                    }
                    else
                    {
                        sessions.Insert(0, meta);
                    }
                },
                ct
            )
            .ConfigureAwait(false);
    }

    /// <summary>need05-03：供压缩服务持有追加锁（与 AppendSessionMessageAsync 同一把锁，天然互斥）。</summary>
    internal SemaphoreSlim GetSessionAppendLock(string sessionId) =>
        _sessionAppendLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    public async Task<bool> UpdateSessionTitleAsync(
        string workspaceId,
        string sessionId,
        string newTitle,
        CancellationToken ct = default
    )
    {
        using var workspaceLease =
            TryAcquireWorkspaceSharedLease(workspaceId)
            ?? throw new InvalidOperationException("WORKSPACE_BUSY");
        var meta = await _sessionRepository
            .LoadSessionMetaAsync(workspaceId, sessionId, ct)
            .ConfigureAwait(false);
        if (meta == null)
            return false;
        meta.Title = string.IsNullOrWhiteSpace(newTitle) ? "未命名会话" : newTitle.Trim();
        // need03-03：任何显式改名（含前端 LLM 精炼回写）即永久冻结，此后 Append 永不覆盖
        meta.TitleLocked = true;
        meta.UpdatedAtUtc = DateTime.UtcNow;
        await _sessionRepository.SaveSessionMetaAsync(workspaceId, meta, ct).ConfigureAwait(false);

        await _sessionRepository
            .MutateSessionsIndexAsync(
                workspaceId,
                sessions =>
                {
                    int idx = sessions.FindIndex(s =>
                        string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (idx >= 0)
                    {
                        sessions[idx].Title = meta.Title;
                        sessions[idx].TitleLocked = true;
                        sessions[idx].UpdatedAtUtc = meta.UpdatedAtUtc;
                    }
                },
                ct
            )
            .ConfigureAwait(false);

        return true;
    }

    public async Task<bool> SetSessionPinnedAsync(
        string workspaceId,
        string sessionId,
        bool isPinned,
        CancellationToken ct = default
    )
    {
        using var workspaceLease =
            TryAcquireWorkspaceSharedLease(workspaceId)
            ?? throw new InvalidOperationException("WORKSPACE_BUSY");
        var meta = await _sessionRepository
            .LoadSessionMetaAsync(workspaceId, sessionId, ct)
            .ConfigureAwait(false);
        if (meta == null)
            return false;

        meta.IsPinned = isPinned;
        meta.UpdatedAtUtc = DateTime.UtcNow;
        await _sessionRepository.SaveSessionMetaAsync(workspaceId, meta, ct).ConfigureAwait(false);

        await _sessionRepository
            .MutateSessionsIndexAsync(
                workspaceId,
                sessions =>
                {
                    int idx = sessions.FindIndex(s =>
                        string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase)
                    );
                    if (idx >= 0)
                    {
                        sessions[idx].IsPinned = isPinned;
                        sessions[idx].UpdatedAtUtc = meta.UpdatedAtUtc;
                    }
                },
                ct
            )
            .ConfigureAwait(false);

        return true;
    }

    public Task<bool> DeleteSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        return _sessionRepository.DeleteSessionAsync(workspaceId, sessionId, ct);
    }

    public Task<string> ExportSessionMarkdownAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    )
    {
        return _sessionRepository.ExportSessionMarkdownAsync(workspaceId, sessionId, ct);
    }

    /// <summary>重放截断：按整轮用户切面提交，返回原文与可复用图片；发送是独立的后续步骤。</summary>
    public async Task<HistoryTruncateResult> TruncateSessionHistoryAsync(
        string workspaceId,
        string sessionId,
        string anchorMessageId,
        bool removeAnchor,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    )
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            return HistoryTruncateResult.Fail("SESSION_NOT_FOUND", "会话不存在");
        if (string.IsNullOrWhiteSpace(anchorMessageId))
            return HistoryTruncateResult.Fail("ANCHOR_NOT_FOUND", "未找到对应消息");
        lease ??= AcquireHistoryLease(workspaceId, sessionId);
        try
        {
            var appendLock = GetSessionAppendLock(sessionId);
            await appendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var meta = await _sessionRepository
                    .LoadSessionMetaAsync(workspaceId, sessionId, ct)
                    .ConfigureAwait(false);
                if (meta == null)
                    return HistoryTruncateResult.Fail("SESSION_NOT_FOUND", "会话不存在");
                var messages = await _sessionRepository
                    .GetMessagesAsync(workspaceId, sessionId, ct)
                    .ConfigureAwait(false);
                int idx = messages.FindIndex(m =>
                    string.Equals(m.Id, anchorMessageId, StringComparison.OrdinalIgnoreCase)
                );
                if (idx < 0)
                    return HistoryTruncateResult.Fail("ANCHOR_NOT_FOUND", "未找到对应消息");
                string role = (messages[idx].Role ?? string.Empty).Trim().ToLowerInvariant();
                if (role != "user" && role != "assistant")
                    return HistoryTruncateResult.Fail("INVALID_ANCHOR_ROLE", "消息角色不支持重放");
                if (!HistoryTurnSlice.TryResolve(messages, anchorMessageId, out var slice))
                    return HistoryTruncateResult.Fail("NO_PRIOR_USER", "未找到所属用户消息");

                int cut = slice.UserIndex;
                var replaySource = messages[cut];
                string? replayText = replaySource.Content;
                if (string.IsNullOrWhiteSpace(replayText))
                    return HistoryTruncateResult.Fail("EMPTY_REPLAY_TEXT", "该消息没有可重放的文本");
                var replayImages = BuildReplayImages(workspaceId, sessionId, replaySource);

                var keptRaw = messages.Take(cut).ToList();
                int removed = messages.Count - keptRaw.Count;
                var (kept, synthetic, orphans) = RebuildHealedHistory(keptRaw);
                var workspaceStore = new WorkspaceSessionStore(_sessionRepository.Storage);
                string bak;
                try
                {
                    var backupInfo = await workspaceStore
                        .BackupWorkspaceAsync(workspaceId, ct)
                        .ConfigureAwait(false);
                    bak = backupInfo.BackupPath;
                }
                catch
                {
                    return HistoryTruncateResult.Fail("REWRITE_ERROR", "备份失败，历史未改动");
                }

                var store = new SessionHistoryStore(
                    new SessionHistoryDb(_sessionRepository.Storage)
                );
                try
                {
                    await store
                        .RewriteMessagesAsync(workspaceId, sessionId, kept, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception rewriteError)
                {
                    LogHistoryFailure(
                        "replay.failed",
                        workspaceId,
                        sessionId,
                        anchorMessageId,
                        rewriteError
                    );
                    return HistoryTruncateResult.Fail("REWRITE_ERROR", "历史重写未完成，请刷新确认");
                }

                try
                {
                    long cutSeq = -1;
                    try
                    {
                        var summaries = await store
                            .GetTimelineSummaryAsync(workspaceId, sessionId, ct)
                            .ConfigureAwait(false);
                        string want = "uturn-" + replaySource.Id;
                        var hit = summaries.FirstOrDefault(s =>
                            string.Equals(s.TurnId, want, StringComparison.Ordinal)
                        );
                        if (hit != null)
                            cutSeq = hit.TurnSeq;
                    }
                    catch { }
                    if (cutSeq > 0)
                        await store
                            .TruncateFromTurnSeqAsync(workspaceId, sessionId, cutSeq, ct)
                            .ConfigureAwait(false);
                    try
                    {
                        await store
                            .CollectOrphanToolOutputsAsync(workspaceId, sessionId, ct)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    meta.MessageCount = kept.Count;
                    var lastSnap = kept.LastOrDefault(m =>
                        m.InputTokens.HasValue && m.InputTokens.Value > 0
                    );
                    meta.TotalInputTokens = lastSnap?.InputTokens ?? 0;
                    meta.TotalCachedTokens = lastSnap?.CachedTokens ?? 0;
                    meta.UpdatedAtUtc = DateTime.UtcNow;
                    await RefreshMetaIndexAsync(workspaceId, sessionId, meta, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception commitError)
                {
                    LogHistoryFailure(
                        "replay.commit",
                        workspaceId,
                        sessionId,
                        anchorMessageId,
                        commitError
                    );
                    throw new TruncateCommitException("历史截断提交状态不确定，请刷新确认，不要重复操作", commitError);
                }

                string recoveryToken = "replay:" + sessionId + ":" + anchorMessageId;
                try
                {
                    HaloLogger.App.Info(
                        "[History] replay.commit ws="
                            + workspaceId
                            + " sess="
                            + sessionId
                            + " anchor="
                            + anchorMessageId
                            + " kept="
                            + kept.Count
                            + " removed="
                            + removed
                            + " synthetic="
                            + synthetic
                            + " orphans="
                            + orphans
                            + " bak="
                            + bak
                    );
                }
                catch { }
                return HistoryTruncateResult.Ok(
                    kept.Count,
                    removed,
                    replayText,
                    bak,
                    replayImages,
                    recoveryToken
                );
            }
            finally
            {
                appendLock.Release();
            }
        }
        finally
        {
            lease.Dispose();
        }
    }

    private static bool IsSafeStoredImageId(string? imageId)
    {
        if (string.IsNullOrWhiteSpace(imageId))
            return false;
        foreach (char c in imageId)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-'))
                return false;
        }
        return true;
    }

    private List<HistoryReplayImageDto> BuildReplayImages(
        string workspaceId,
        string sessionId,
        UnifiedChatMessage source
    )
    {
        var result = new List<HistoryReplayImageDto>();
        foreach (var image in source.Images ?? new List<ChatImageRef>())
        {
            bool lost = true;
            if (IsSafeStoredImageId(image.ImageId))
            {
                string? path = ImageAttachmentStore.FindImagePath(
                    _sessionRepository.Storage.CurrentDataRoot,
                    workspaceId,
                    sessionId,
                    image.ImageId
                );
                string mime = string.IsNullOrWhiteSpace(image.Mime)
                    ? ImageAttachmentStore.MimeFromExtension(image.FileName)
                    : image.Mime;
                if (
                    !string.IsNullOrWhiteSpace(path)
                    && File.Exists(path)
                    && ImageAttachmentStore.TryReadBounded(
                        path,
                        ImageAttachmentStore.MaxImageBytes,
                        out var bytes
                    )
                    && bytes != null
                    && ImageAttachmentStore.CheckMagic(bytes, mime)
                )
                    lost = false;
            }
            if (lost)
            {
                try
                {
                    HaloLogger.App.Warn(
                        "[History] image.reuse.miss ws="
                            + workspaceId
                            + " sess="
                            + sessionId
                            + " image="
                            + image.ImageId
                    );
                }
                catch { }
            }
            result.Add(HistoryReplayImageDto.FromReference(image, lost));
        }
        return result;
    }

    private static void LogHistoryFailure(
        string stage,
        string workspaceId,
        string sessionId,
        string anchorMessageId,
        Exception error
    )
    {
        try
        {
            HaloLogger.App.Error(
                "[History] "
                    + stage
                    + " ws="
                    + workspaceId
                    + " sess="
                    + sessionId
                    + " anchor="
                    + anchorMessageId,
                error
            );
        }
        catch { }
    }
}
