#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 子会话列表排序契约：按创建时间倒序（最新在最上面），同刻以 Id 降序保稳定，坏时间垫底；只返回本父会话的子项。
/// 用内存仓储驱动 <see cref="WorkspaceSessionService.GetSubSessionsAsync"/>，不触碰磁盘索引的读时修复，故坏时间可原样构造。
/// </summary>
public sealed class SubSessionListOrderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly StubSessionRepository _repository;
    private readonly WorkspaceSessionService _service;

    public SubSessionListOrderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloAgentSubOrder_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _repository = new StubSessionRepository();
        _service = new WorkspaceSessionService(_repository);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private static SessionMetadata Sub(string id, string parentId, DateTime createdAtUtc) =>
        new()
        {
            Id = id,
            WorkspaceId = "ws_order_test",
            Title = id,
            ParentSessionId = parentId,
            AgentRole = "sub",
            SessionKind = "sub",
            CreatedAtUtc = createdAtUtc,
            UpdatedAtUtc =
                createdAtUtc == default
                    ? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    : createdAtUtc,
        };

    private void Seed(params SessionMetadata[] sessions) => _repository.Index.AddRange(sessions);

    [Fact(DisplayName = "子会话列表按创建时间倒序返回")]
    public async Task GetSubSessions_ReturnsCreatedAtDescending()
    {
        var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
        Seed(
            Sub("sess_old", "parent_main", t1),
            Sub("sess_new", "parent_main", t3),
            Sub("sess_mid", "parent_main", t2)
        );

        var subs = await _service.GetSubSessionsAsync("ws_order_test", "parent_main");

        Assert.Equal(
            new[] { "sess_new", "sess_mid", "sess_old" },
            subs.Select(s => s.Id).ToArray()
        );
    }

    [Fact(DisplayName = "同刻创建时按 Id 降序保稳定")]
    public async Task GetSubSessions_SameInstantFallsBackToIdDescending()
    {
        var t = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        Seed(
            Sub("sess_a", "parent_main", t),
            Sub("sess_c", "parent_main", t),
            Sub("sess_b", "parent_main", t)
        );

        var subs = await _service.GetSubSessionsAsync("ws_order_test", "parent_main");

        Assert.Equal(new[] { "sess_c", "sess_b", "sess_a" }, subs.Select(s => s.Id).ToArray());
    }

    [Fact(DisplayName = "坏时间子会话垫底且组内按 Id 降序")]
    public async Task GetSubSessions_BadTimesSinkToBottom()
    {
        var normal = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
        var ancient = new DateTime(1999, 12, 31, 23, 59, 59, DateTimeKind.Utc);
        Seed(
            Sub("sess_bad_zero_a", "parent_main", default),
            Sub("sess_ok", "parent_main", normal),
            Sub("sess_bad_old_b", "parent_main", ancient),
            Sub("sess_bad_zero_c", "parent_main", default)
        );

        var subs = await _service.GetSubSessionsAsync("ws_order_test", "parent_main");

        // 正常项在最上面（倒序第一）；坏时间组内先按时间降序（1999 在零值之前），再按 Id 降序。
        Assert.Equal(
            new[] { "sess_ok", "sess_bad_old_b", "sess_bad_zero_c", "sess_bad_zero_a" },
            subs.Select(s => s.Id).ToArray()
        );
    }

    [Fact(DisplayName = "父会话无子或父 id 空白时返回空列表")]
    public async Task GetSubSessions_EmptyParentReturnsEmpty()
    {
        var t = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        Seed(Sub("sess_child", "parent_main", t));

        Assert.Empty(await _service.GetSubSessionsAsync("ws_order_test", "parent_other"));
        Assert.Empty(await _service.GetSubSessionsAsync("ws_order_test", "  "));
        Assert.Empty(await _service.GetSubSessionsAsync("ws_order_test", ""));
        Assert.Empty(await _service.GetSubSessionsAsync("", "parent_main"));
    }

    [Fact(DisplayName = "只返回本父会话的子项且父 id 大小写不敏感")]
    public async Task GetSubSessions_OnlyOwnParentChildren()
    {
        var t1 = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
        Seed(
            Sub("sess_own_old", "PARENT_MAIN", t1),
            Sub("sess_other", "parent_other", t3),
            Sub("sess_own_new", "parent_main", t2),
            Sub("sess_main_self", "", t3)
        );

        var subs = await _service.GetSubSessionsAsync("ws_order_test", "parent_main");

        Assert.Equal(new[] { "sess_own_new", "sess_own_old" }, subs.Select(s => s.Id).ToArray());
    }

    private sealed class StubSessionRepository : ISessionRepository
    {
        public List<SessionMetadata> Index { get; } = new();

        public IStoragePathProvider Storage => throw new NotSupportedException("排序契约测试不访问存储路径。");

        public Task<List<SessionMetadata>> LoadSessionsIndexAsync(
            string workspaceId,
            CancellationToken ct = default
        ) => Task.FromResult(new List<SessionMetadata>(Index));

        public Task<List<SessionMetadata>> LoadSessionsIndexStrictAsync(
            string workspaceId,
            CancellationToken ct = default
        ) => LoadSessionsIndexAsync(workspaceId, ct);

        public Task SaveSessionsIndexAsync(
            string workspaceId,
            List<SessionMetadata> sessions,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task MutateSessionsIndexAsync(
            string workspaceId,
            Action<List<SessionMetadata>> mutate,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<List<WorkspaceInfo>> LoadWorkspacesIndexAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkspaceInfo?> MutateWorkspacesIndexAsync(
            Func<List<WorkspaceInfo>, WorkspaceInfo?> mutate,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task SaveWorkspacesIndexAsync(
            List<WorkspaceInfo> workspaces,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<SessionMetadata?> LoadSessionMetaAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task SaveSessionMetaAsync(
            string workspaceId,
            SessionMetadata meta,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task AppendMessageAsync(
            string workspaceId,
            string sessionId,
            UnifiedChatMessage message,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<long> AppendCompactStubAsync(
            string workspaceId,
            string sessionId,
            UnifiedChatMessage stubMessage,
            TurnSummary stubTurn,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<List<UnifiedChatMessage>> GetMessagesAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<List<UnifiedChatMessage>> GetActiveContextMessagesAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<UnifiedChatMessage> StreamMessagesAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<bool> DeleteSessionAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<SessionDeletionStorageResult> DeleteSessionTreeAsync(
            string workspaceId,
            IReadOnlyList<SessionDeletionNode> nodes,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<HistoryRollbackResult> RollbackCreatedSessionAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<bool> DeleteWorkspaceDirectoryAsync(
            string workspaceId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<string> ExportSessionMarkdownAsync(
            string workspaceId,
            string sessionId,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public string GetWorkspaceDirectory(string workspaceId) =>
            throw new NotSupportedException();

        public string GetSessionDirectory(string workspaceId, string sessionId) =>
            throw new NotSupportedException();

        public string GetAttachmentsDirectory(string workspaceId, string sessionId) =>
            throw new NotSupportedException();

        public Task<ChatImageRef> SaveImageAttachmentAsync(
            string workspaceId,
            string sessionId,
            string fileName,
            string mime,
            byte[] bytes,
            int width,
            int height,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public string? FindAttachmentPath(string workspaceId, string sessionId, string imageId) =>
            throw new NotSupportedException();
    }
}
