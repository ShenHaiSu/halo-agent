#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Host.Desktop.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 角色扮演发送链路的文件系统落点验收：消息、元数据与会话索引都进角色扮演空间目录，
/// 工作区会话目录下不产生带 scope 前缀的目录或孤儿。全部使用临时数据根。
/// </summary>
public sealed class RoleplaySendPathRoutingTests : IDisposable
{
    private const string SpaceId = "rp_20261220_sendpath01";
    private const string MessageId = "msg_send_path_user";

    private readonly string _root;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly WorkspaceSessionService _service;

    public RoleplaySendPathRoutingTests()
    {
        string tag = Guid.NewGuid().ToString("N");
        _root = Path.Combine(Path.GetTempPath(), "HaloRpSendPath_" + tag);
        _bootstrapRoot = Path.Combine(Path.GetTempPath(), "HaloRpSendPathBoot_" + tag);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _root,
            customFallbackDataRoot: _root
        );
        _service = new WorkspaceSessionService(new SessionRepository(_storage));
    }

    public void Dispose()
    {
        foreach (string dir in new[] { _root, _bootstrapRoot })
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            { /* 忽略测试临时目录清理异常 */
            }
        }
    }

    [Fact(DisplayName = "角色扮演发送端到端：消息落独立库，元数据与会话索引写在空间目录，工作区目录无 scope 残留")]
    public async Task RoleplaySendWritesFilesUnderSpaceDirectory()
    {
        string workspaceId = RoleplayWorkspaceScope.EncodeWorkspaceId(SpaceId);
        string sessionId = SpaceId;

        bool appended = await _service.AppendSessionMessageAsync(
            workspaceId,
            sessionId,
            new UnifiedChatMessage
            {
                Id = MessageId,
                Role = "user",
                Content = "角色扮演发送链路落盘验证",
                CreatedAtUtc = DateTime.UtcNow
            }
        );

        Assert.True(appended);

        string dbPath = _storage.GetRoleplayDbPath(SpaceId);
        Assert.True(File.Exists(dbPath));
        using (var conn = SessionHistoryDb.OpenConnection(dbPath))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $sid AND id = $id;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$id", MessageId);
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        string spaceDir = Path.Combine(_storage.RoleplayDirectory, SpaceId);
        string metaPath = Path.Combine(spaceDir, "meta.json");
        string indexPath = Path.Combine(spaceDir, "sessions-index.json");
        Assert.True(File.Exists(metaPath));
        Assert.True(File.Exists(indexPath));
        Assert.Contains(sessionId, File.ReadAllText(metaPath));
        Assert.Contains(sessionId, File.ReadAllText(indexPath));

        if (Directory.Exists(_storage.SessionsDirectory))
        {
            string[] workspaceDirs = Directory.GetDirectories(_storage.SessionsDirectory);
            Assert.DoesNotContain(
                workspaceDirs,
                dir =>
                    Path.GetFileName(dir)
                        .Contains(RoleplayWorkspaceScope.ScopePrefix, StringComparison.Ordinal)
            );
            Assert.DoesNotContain(
                workspaceDirs,
                dir =>
                    Path.GetFileName(dir)
                        .StartsWith(
                            RoleplayWorkspaceScope.WorkspaceIdPrefix,
                            StringComparison.Ordinal
                        )
            );
        }
        Assert.False(
            File.Exists(Path.Combine(_storage.SessionsDirectory, workspaceId, "history.db"))
        );
        Assert.False(
            File.Exists(
                Path.Combine(_storage.SessionsDirectory, workspaceId, sessionId, "meta.json")
            )
        );
    }

    [Fact(DisplayName = "文件系统路径按 scope 分流：角色扮演进空间目录，普通工作区逐字节保持原布局")]
    public void FileSystemPathsRouteByScope()
    {
        string scope = RoleplayWorkspaceScope.EncodeWorkspaceId(SpaceId);
        string spaceDir = Path.Combine(_storage.RoleplayDirectory, SpaceId);

        Assert.Equal(spaceDir, _storage.GetTurnSessionDirectory(scope, SpaceId));
        Assert.Equal(spaceDir, _storage.GetSessionDirectory(scope, SpaceId));
        Assert.Equal(
            Path.Combine(spaceDir, "meta.json"),
            new SessionRepository(_storage).GetSessionMetaPath(scope, SpaceId)
        );
        Assert.Equal(
            Path.Combine(spaceDir, "sessions-index.json"),
            _storage.GetTurnSessionsIndexPath(scope)
        );
        Assert.Equal(
            Path.Combine(spaceDir, "attachments"),
            ImageAttachmentStore.GetAttachmentsDir(_storage.CurrentDataRoot, scope, SpaceId)
        );
        Assert.Equal(
            Path.Combine(spaceDir, "tool-outputs"),
            _storage.GetSessionToolOutputsDir(scope, SpaceId)
        );

        const string workspaceId = "ws_plain";
        const string sessionId = "sess_plain";
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, workspaceId, sessionId),
            _storage.GetTurnSessionDirectory(workspaceId, sessionId)
        );
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, workspaceId, "sessions-index.json"),
            _storage.GetTurnSessionsIndexPath(workspaceId)
        );
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, workspaceId, sessionId, "meta.json"),
            new SessionRepository(_storage).GetSessionMetaPath(workspaceId, sessionId)
        );
        Assert.Equal(
            Path.Combine(_storage.SessionsDirectory, workspaceId, sessionId, "attachments"),
            ImageAttachmentStore.GetAttachmentsDir(_storage.CurrentDataRoot, workspaceId, sessionId)
        );
    }
}
