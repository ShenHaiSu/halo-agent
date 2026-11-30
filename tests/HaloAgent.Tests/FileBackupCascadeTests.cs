#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>删除级联与留档开关验收：会话删除 / Purge / Unbind 的备份清理语义。</summary>
public sealed class FileBackupCascadeTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storage;
    private readonly SessionRepository _repository;
    private readonly WorkspaceLifecycleGate _gate = new();
    private readonly WorkspaceSessionService _service;
    private readonly string _projectRoot;
    private readonly WorkspaceInfo _workspace;

    public FileBackupCascadeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"BackupCascade_{Guid.NewGuid():N}");
        _bootstrapRoot = Path.Combine(
            Path.GetTempPath(),
            $"BackupCascadeBootstrap_{Guid.NewGuid():N}"
        );
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storage = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _repository = new SessionRepository(_storage);
        _service = new WorkspaceSessionService(
            _repository,
            new SessionOperationCoordinator(),
            _gate
        );
        _projectRoot = Path.Combine(_tempRoot, "Projects", "CascadeProject");
        Directory.CreateDirectory(_projectRoot);
        _workspace = _service
            .AddOrUpdateWorkspaceAsync(_projectRoot, "级联测试")
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        foreach (string root in new[] { _tempRoot, _bootstrapRoot })
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch
            {
                // 忽略
            }
        }
    }

    private string BackupDir(string wsId, string sessId) =>
        Path.Combine(_storage.CurrentDataRoot, "backups", wsId, sessId);

    private void WriteBackup(string wsId, string sessId)
    {
        string dir = BackupDir(wsId, sessId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.bak"), new string('x', 10));
        File.WriteAllText(Path.Combine(dir, "a.bak.meta.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "index.json"), "[]");
    }

    private void SetPurgeSwitch(bool on)
    {
        var settings = _storage.LoadAppSettings();
        settings.PurgeFileBackupsOnSessionDelete = on;
        _storage.SaveAppSettingsAsync(settings).GetAwaiter().GetResult();
    }

    private async Task<string> CreateSessionAsync()
    {
        var session = await _service
            .CreateSessionAsync(_workspace.Id, "级联会话")
            .ConfigureAwait(false);
        return session.Id;
    }

    // ===== 单会话删除 =====

    [Fact]
    public async Task 开关false_删会话保留备份()
    {
        SetPurgeSwitch(false);
        string sessId = await CreateSessionAsync();
        WriteBackup(_workspace.Id, sessId);

        await _service.DeleteSessionTreeAsync(_workspace.Id, sessId);

        Assert.True(Directory.Exists(BackupDir(_workspace.Id, sessId)));
    }

    [Fact]
    public async Task 开关true_删会话清备份()
    {
        SetPurgeSwitch(true);
        string sessId = await CreateSessionAsync();
        WriteBackup(_workspace.Id, sessId);

        await _service.DeleteSessionTreeAsync(_workspace.Id, sessId);

        Assert.False(Directory.Exists(BackupDir(_workspace.Id, sessId)));
    }

    // ===== Unbind 永不删备份 =====

    [Fact]
    public async Task Unbind_永不删备份()
    {
        SetPurgeSwitch(true); // 即使开关开，Unbind 也不删
        string sessId = await CreateSessionAsync();
        WriteBackup(_workspace.Id, sessId);

        var result = await _service.RemoveWorkspaceV2Async(
            _workspace.Id,
            WorkspaceRemovalMode.Unbind
        );

        Assert.True(
            result.Outcome == WorkspaceRemovalOutcome.Completed
                || result.Outcome == WorkspaceRemovalOutcome.CompletedWithWarnings
        );
        Assert.True(Directory.Exists(BackupDir(_workspace.Id, sessId)));
    }

    // ===== Purge =====

    [Fact]
    public async Task Purge开关true_备份消失()
    {
        SetPurgeSwitch(true);
        string sessId = await CreateSessionAsync();
        WriteBackup(_workspace.Id, sessId);
        string wsBackupRoot = Path.Combine(_storage.CurrentDataRoot, "backups", _workspace.Id);

        var result = await _service.RemoveWorkspaceV2Async(
            _workspace.Id,
            WorkspaceRemovalMode.Purge
        );

        Assert.Equal(WorkspaceRemovalOutcome.Completed, result.Outcome);
        Assert.False(Directory.Exists(wsBackupRoot));
    }

    [Fact]
    public async Task Purge开关false_备份保留()
    {
        SetPurgeSwitch(false);
        string sessId = await CreateSessionAsync();
        WriteBackup(_workspace.Id, sessId);
        string wsBackupRoot = Path.Combine(_storage.CurrentDataRoot, "backups", _workspace.Id);

        var result = await _service.RemoveWorkspaceV2Async(
            _workspace.Id,
            WorkspaceRemovalMode.Purge
        );

        Assert.Equal(WorkspaceRemovalOutcome.Completed, result.Outcome);
        Assert.True(Directory.Exists(wsBackupRoot));
    }
}
