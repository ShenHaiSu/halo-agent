using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.LlmGateway.Models;

namespace HaloAgent.Services;

// Stage 6 Step 1：继承消费端窄接口（TokenBudgetService 已迁入 HaloAgent.Services），3 个只读方法签名逐项对齐。
public interface IWorkspaceSessionService : ITokenBudgetSessionSource
{
    /// <summary>工作区共享生命周期租约；删除树持独占租约时返回 null。</summary>
    IDisposable? TryAcquireWorkspaceSharedLease(string workspaceId);

    Task<List<WorkspaceInfo>> GetAllWorkspacesAsync(CancellationToken ct = default);
    Task<WorkspaceInfo?> GetWorkspaceAsync(string workspaceId, CancellationToken ct = default);
    Task<WorkspaceInfo> AddOrUpdateWorkspaceAsync(
        string rootPath,
        string? customName = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// 设置工作区显示别名（纯前端视觉；不触碰 Name/RootPath，不影响提示词与请求头）。
    /// 传 null/空白 = 清除别名（界面回退显示 Name）。工作区不存在返回 null。
    /// </summary>
    Task<WorkspaceInfo?> SetWorkspaceAliasAsync(
        string workspaceId,
        string? alias,
        CancellationToken ct = default
    );
    Task<bool> RemoveWorkspaceAsync(
        string workspaceId,
        bool deletePhysicalSessionFolder = true,
        CancellationToken ct = default
    );

    /// <summary>
    /// 显式双模式移除工作区：解绑保留会话数据，彻底删除只清理两个明确根目录。
    /// cancelWorkspaceSessions 用于 Purge 前取消该工作区全部已知会话。
    /// </summary>
    Task<WorkspaceRemovalResult> RemoveWorkspaceV2Async(
        string workspaceId,
        WorkspaceRemovalMode mode,
        CancellationToken ct = default,
        Action<string>? cancelWorkspaceSessions = null
    );

    Task<bool> SetWorkspacePreferenceAsync(
        string workspaceId,
        string? providerId,
        string? modelId,
        CancellationToken ct = default
    );
    Task<bool> TouchWorkspaceAsync(string workspaceId, CancellationToken ct = default);

    new Task<List<SessionMetadata>> GetSessionsByWorkspaceAsync(
        string workspaceId,
        CancellationToken ct = default
    );
    Task<SessionMetadata> CreateSessionAsync(
        string workspaceId,
        string? title = null,
        string? providerId = null,
        string? modelId = null,
        CancellationToken ct = default
    );

    /// <summary>need13：建子会话（扁平寄宿；老 CreateSessionAsync 委托此方法 parent=null）。</summary>
    Task<SessionMetadata> CreateSubSessionAsync(
        string workspaceId,
        string? title,
        string? providerId,
        string? modelId,
        string? parentSessionId,
        string agentRole,
        string? subLabel,
        string? createdByCallId,
        string? taskPrompt,
        CancellationToken ct = default
    );

    /// <summary>need13：查主下全部子（创建时间正序）。</summary>
    Task<List<SessionMetadata>> GetSubSessionsAsync(
        string workspaceId,
        string parentSessionId,
        CancellationToken ct = default
    );
    Task<SessionMetadata?> GetSubSessionAsync(
        string workspaceId,
        string parentSessionId,
        string subSessionId,
        CancellationToken ct = default
    );

    /// <summary>
    /// 挂起删除：仅在会话级追加锁内落盘墓碑（不取消任何回合、不排队工作区独占门），
    /// 并登记后台续删。回合自然收尾后由 DeletePendingSessionsAsync 物理清树。
    /// </summary>
    Task<SessionDeletionResult> MarkSessionPendingDeletionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );

    /// <summary>扫描全部工作区的墓碑会话并清树；供回合收尾与启动恢复调用，幂等。</summary>
    Task<int> DeletePendingSessionsAsync(CancellationToken ct = default);

    /// <summary>严格级联删除会话树：先备份，数据库单事务提交，再清理目录与索引并报告残留。</summary>
    Task<SessionDeletionResult> DeleteSessionTreeAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default,
        Action<string>? cancelSessionTree = null
    );
    Task<SessionMetadata?> GetSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );
    Task<List<UnifiedChatMessage>> GetSessionMessagesAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );

    /// <summary>P007：活跃切片（真正进模型上下文的那段）。无桩会话等价于全量。</summary>
    new Task<List<UnifiedChatMessage>> GetActiveContextMessagesAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );

    /// <summary>P007：最后一个压缩桩（无桩返回 null）。预算暂存态/诊断用。</summary>
    new Task<CompactStubInfo?> GetLastCompactStubAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );
    Task<bool> AppendSessionMessageAsync(
        string workspaceId,
        string sessionId,
        UnifiedChatMessage message,
        CancellationToken ct = default
    );

    /// <summary>
    /// 显式写回子会话状态（meta.json 与 sessions-index.json 同步）。
    /// 返回 false 表示会话不存在；耗时操作异步返回，桥接线程不得同步阻塞。
    /// </summary>
    Task<bool> UpdateSubStatusAsync(
        string workspaceId,
        string sessionId,
        string status,
        CancellationToken ct = default
    );

    /// <summary>重放截断（removeAnchor=true 为重放模式：按前驱 user 切面并返回复发原文）。</summary>
    Task<HistoryTruncateResult> TruncateSessionHistoryAsync(
        string workspaceId,
        string sessionId,
        string anchorMessageId,
        bool removeAnchor,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    );

    /// <summary>分支（includeAnchor=true 含锚轮，false 排除锚点）。</summary>
    Task<SessionMetadata> BranchSessionAsync(
        string workspaceId,
        string sourceSessionId,
        string anchorMessageId,
        bool includeAnchor,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    );

    /// <summary>孤儿 tool_calls 愈合：缺回包的补 synthetic cancelled tool，无主 tool 消息直接清理。</summary>
    Task<HistoryHealResult> HealSessionHistoryAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    );

    /// <summary>删除单条消息（删后顺带愈合，保证历史仍可直接发模型）。</summary>
    Task<HistoryDeleteResult> DeleteSessionMessageAsync(
        string workspaceId,
        string sessionId,
        string messageId,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    );

    /// <summary>删除锚点所属整轮：messages/turns/blocks 单事务提交，失败全部回滚。</summary>
    Task<HistoryTurnDeleteResult> DeleteSessionTurnAsync(
        string workspaceId,
        string sessionId,
        string anchorMessageId,
        CancellationToken ct = default,
        SessionOperationLease? lease = null
    );
    Task<bool> UpdateSessionTitleAsync(
        string workspaceId,
        string sessionId,
        string newTitle,
        CancellationToken ct = default
    );
    Task<bool> SetSessionPinnedAsync(
        string workspaceId,
        string sessionId,
        bool isPinned,
        CancellationToken ct = default
    );
    Task<bool> DeleteSessionAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );
    Task<string> ExportSessionMarkdownAsync(
        string workspaceId,
        string sessionId,
        CancellationToken ct = default
    );
}
