using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Services;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;

namespace Host.Desktop.Bridge;

/// <summary>Timeline summary bridge: directory and process box counts come straight from the timeline store.</summary>
public sealed partial class HostBridgeFacade
{
    private WorkspaceSessionStore CreateWorkspaceStore()
    {
        return new WorkspaceSessionStore(_storageManager, _sessionRepository);
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<
        List<TurnSummary>
    >> GetTimelineSummary(string workspaceId, string sessionId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<List<TurnSummary>>.Fail(
                    "INVALID_SESSION",
                    "Workspace and session must not be empty."
                );
            }

            var probe = new SessionHistoryStore(_storageManager);
            try
            {
                await probe.CheckOnceAsync(workspaceId, sessionId).ConfigureAwait(false);
            }
            catch { }
            var store = CreateWorkspaceStore();
            var summaries = await store
                .GetSummaryAsync(workspaceId, sessionId)
                .ConfigureAwait(false);
            var messageRefs = await store
                .GetMessageRefsAsync(workspaceId, sessionId)
                .ConfigureAwait(false);
            HistoryAnchorProjector.Project(summaries, messageRefs);

            // 历史孤儿只读投影：补出 messages 有 user、turns 无摘要的取消轮，不写库。
            var representedIds = HistoryTurnProjector.CollectRepresentedUserIds(summaries);
            var missingRefs = HistoryTurnProjector.FindMissingUserRefs(messageRefs, representedIds);
            var missingUsers =
                missingRefs.Count == 0
                    ? new List<HistoryUserTurn>()
                    : await store
                        .GetUserTurnsAsync(
                            workspaceId,
                            sessionId,
                            missingRefs.ConvertAll(r => r.Id)
                        )
                        .ConfigureAwait(false);
            bool hasActiveTurn = _activeSessionTokens.ContainsKey("agent:" + sessionId.Trim());
            var projected = HistoryTurnProjector.ProjectMissingUserTurns(
                summaries,
                messageRefs,
                missingUsers,
                hasActiveTurn
            );
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<TurnSummary>>.Success(
                projected as List<TurnSummary> ?? new List<TurnSummary>(projected)
            );
        }
        catch (LegacySessionFormatException ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<TurnSummary>>.Fail(
                "LEGACY_SESSION",
                ex.Message
            );
        }
        catch (UnsupportedFormatException ex)
        {
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<TurnSummary>>.Fail(
                "UNSUPPORTED_FORMAT",
                ex.Message
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetTimelineSummary failed for session '" + sessionId + "'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<TurnSummary>>.Fail(
                "TIMELINE_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>> GetBlockContents(
        string workspaceId,
        string sessionId,
        string[] blockIds
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>.Fail(
                    "INVALID_SESSION",
                    "Workspace and session must not be empty."
                );
            }
            var store = CreateWorkspaceStore();
            try
            {
                await store.GetSummaryAsync(workspaceId, sessionId).ConfigureAwait(false);
            }
            catch (LegacySessionFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>.Fail(
                    "LEGACY_SESSION",
                    ex.Message
                );
            }
            catch (UnsupportedFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>.Fail(
                    "UNSUPPORTED_FORMAT",
                    ex.Message
                );
            }
            var probe = new SessionHistoryStore(_storageManager);
            var (items, missing) = await probe
                .GetBlockContentsAsync(workspaceId, sessionId, blockIds ?? Array.Empty<string>())
                .ConfigureAwait(false);
            return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>.Success(
                new TimelineBlockContentsResponse { Items = items, Missing = missing }
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetBlockContents failed for session '" + sessionId + "'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineBlockContentsResponse>.Fail(
                "TIMELINE_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>> GetToolResult(
        string workspaceId,
        string sessionId,
        string turnId,
        string callId
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Fail(
                    "INVALID_SESSION",
                    "Workspace and session must not be empty."
                );
            }
            var store = CreateWorkspaceStore();
            TimelineToolResult? result;
            try
            {
                result = await store
                    .GetToolResultAsync(
                        workspaceId,
                        sessionId,
                        turnId ?? string.Empty,
                        callId ?? string.Empty
                    )
                    .ConfigureAwait(false);
            }
            catch (LegacySessionFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Fail(
                    "LEGACY_SESSION",
                    ex.Message
                );
            }
            catch (UnsupportedFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Fail(
                    "UNSUPPORTED_FORMAT",
                    ex.Message
                );
            }
            if (result == null)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Fail(
                    "BLOCK_MISSING",
                    "Tool result not found."
                );
            }
            return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Success(result);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetToolResult failed for session '" + sessionId + "'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<TimelineToolResult>.Fail(
                "TIMELINE_ERROR",
                ex.Message
            );
        }
    }

    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>> GetTurnBlockIds(
        string workspaceId,
        string sessionId,
        string turnId
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(sessionId))
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>.Fail(
                    "INVALID_SESSION",
                    "Workspace and session must not be empty."
                );
            }
            var store = CreateWorkspaceStore();
            List<TimelineBlockContent> blocks;
            try
            {
                blocks = await store
                    .GetBlockIdsAsync(workspaceId, sessionId, turnId ?? string.Empty)
                    .ConfigureAwait(false);
            }
            catch (LegacySessionFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>.Fail(
                    "LEGACY_SESSION",
                    ex.Message
                );
            }
            catch (UnsupportedFormatException ex)
            {
                return HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>.Fail(
                    "UNSUPPORTED_FORMAT",
                    ex.Message
                );
            }
            var ids = new List<string>(blocks.Count);
            foreach (var block in blocks)
            {
                if (block != null && !string.IsNullOrWhiteSpace(block.BlockId))
                {
                    ids.Add(block.BlockId);
                }
            }
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>.Success(ids);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetTurnBlockIds failed for session '" + sessionId + "'", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<List<string>>.Fail(
                "TIMELINE_ERROR",
                ex.Message
            );
        }
    }
}
