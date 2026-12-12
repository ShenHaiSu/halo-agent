#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway.Models;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.LlmGateway.Models;
using Host.Desktop.Services;
using Xunit;

namespace HaloAgent.Tests;

public sealed class TurnErrorPersistenceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly StoragePathManager _storageManager;
    private readonly WorkspaceSessionService _service;
    private readonly SessionHistoryStore _store;
    private readonly WorkspaceInfo _workspace;

    public TurnErrorPersistenceTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloErrPersist_" + Guid.NewGuid().ToString("N")
        );
        _bootstrapRoot = Path.Combine(
            Path.GetTempPath(),
            "HaloErrPersistBoot_" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storageManager = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        var repository = new SessionRepository(_storageManager);
        _service = new WorkspaceSessionService(repository);
        _store = new SessionHistoryStore(_storageManager);
        _workspace = _service
            .AddOrUpdateWorkspaceAsync(Path.Combine(_tempRoot, "Project"), "错误归档测试")
            .GetAwaiter()
            .GetResult();
    }

    public void Dispose()
    {
        TryDelete(_tempRoot);
        TryDelete(_bootstrapRoot);
    }

    [Fact]
    public void GatewayError_PathA_CarriesHttpStatus()
    {
        var evt = UnifiedStreamEvent.Error("HTTP_401", "unauthorized", 401);
        Assert.Equal(UnifiedStreamEventKind.StreamError, evt.Kind);
        Assert.Equal("HTTP_401", evt.ErrorCode);
        Assert.Equal(401, evt.HttpStatus);
        var dto = SessionStreamEventDto.FromUnifiedEvent("sess", evt);
        Assert.Equal(401, dto.HttpStatus);
        Assert.Equal("HTTP_401", dto.ErrorCode);
    }

    [Fact]
    public void GatewayError_PathB_KeepsUpstreamCodeWithoutHttpStatus()
    {
        var evt = UnifiedStreamEvent.Error("model_not_found", "Responses API 执行失败");
        Assert.Null(evt.HttpStatus);
        var dto = SessionStreamEventDto.FromUnifiedEvent("sess", evt);
        Assert.Null(dto.HttpStatus);
        Assert.Equal("model_not_found", dto.ErrorCode);
    }

    [Fact]
    public async Task EnsureTurnEnded_ErrorRoundTrip_PersistsCodeAndHttp()
    {
        var session = await _service.CreateSessionAsync(
            _workspace.Id,
            "错误轮",
            ct: CancellationToken.None
        );
        var fallback = new TurnSummary
        {
            TurnId = "uturn-err-1",
            TurnSeq = 0,
            IterEnd = 0,
            UserPreview = "bad model",
            UserContent = "bad model",
            Status = TimelineTurnStatus.Error,
            LastRequestId = "req-err-1",
            CreatedAtUtc = DateTime.UtcNow.ToString("o"),
            UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
            AnchorKey = "uturn-err-1",
        };

        bool ok = await _store.EnsureTurnEndedAsync(
            _workspace.Id,
            session.Id,
            fallback.TurnId,
            TimelineTurnStatus.Error,
            fallback,
            CancellationToken.None,
            "HTTP_404",
            "模型名写错",
            404
        );
        Assert.True(ok);
        var turn = Assert.Single(await _store.GetTimelineSummaryAsync(_workspace.Id, session.Id));
        Assert.Equal("HTTP_404", turn.ErrorCode);
        Assert.Equal("模型名写错", turn.ErrorMessage);
        Assert.Equal(404, turn.HttpStatus);
    }

    [Fact]
    public async Task EnsureTurnEnded_NonError_ClearsResidualError()
    {
        var session = await _service.CreateSessionAsync(
            _workspace.Id,
            "残留清理",
            ct: CancellationToken.None
        );
        var fallback = new TurnSummary
        {
            TurnId = "uturn-err-2",
            UserPreview = "q",
            UserContent = "q",
            Status = TimelineTurnStatus.Error,
            LastRequestId = "req-err-2",
            CreatedAtUtc = DateTime.UtcNow.ToString("o"),
            UpdatedAtUtc = DateTime.UtcNow.ToString("o"),
            AnchorKey = "uturn-err-2",
        };
        Assert.True(
            await _store.EnsureTurnEndedAsync(
                _workspace.Id,
                session.Id,
                fallback.TurnId,
                TimelineTurnStatus.Error,
                fallback,
                CancellationToken.None,
                "HTTP_500",
                "boom",
                500
            )
        );
        Assert.True(
            await _store.EnsureTurnEndedAsync(
                _workspace.Id,
                session.Id,
                fallback.TurnId,
                TimelineTurnStatus.Cancelled,
                null,
                CancellationToken.None
            )
        );
        var turn = Assert.Single(await _store.GetTimelineSummaryAsync(_workspace.Id, session.Id));
        Assert.Equal(TimelineTurnStatus.Cancelled, turn.Status);
        Assert.Null(turn.ErrorCode);
        Assert.Null(turn.ErrorMessage);
        Assert.Null(turn.HttpStatus);
    }

    [Fact]
    public async Task WorkspaceSchema_EnsureSchema_MigratesOldLibrary()
    {
        var session = await _service.CreateSessionAsync(
            _workspace.Id,
            "迁移校验",
            ct: CancellationToken.None
        );
        var db = new SessionHistoryDb(_storageManager);
        string path = db.GetWorkspaceDbPath(_workspace.Id);
        using (var conn = SessionHistoryDb.OpenConnection(path))
        {
            WorkspaceHistorySchema.EnsureSchema(conn);
            using var probe = conn.CreateCommand();
            probe.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('turns') WHERE name='error_code';";
            Assert.True(Convert.ToInt32(probe.ExecuteScalar()) > 0);
        }
        var store = new SessionHistoryStore(_storageManager);
        var summaries = await store.GetTimelineSummaryAsync(_workspace.Id, session.Id);
        Assert.NotNull(summaries);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch { }
    }
}
