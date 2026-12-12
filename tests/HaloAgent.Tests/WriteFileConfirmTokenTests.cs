#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Tools;
using HaloAgent.Tools.BuiltIn;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>write_file 一次性确认票据回归矩阵（执行层：成功/一次性/文件变/跨会话/跨文件/过期/dry_run/空串/缺参/残票清理）。</summary>
[Collection("Serial-Ticket")]
public sealed class WriteFileConfirmTokenTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapRoot;
    private readonly string _projectDir;
    private readonly StoragePathManager _storageManager;
    private readonly SessionRepository _repository;
    private readonly WorkspaceSessionService _service;
    private readonly ToolRegistry _registry;
    private readonly WorkspaceInfo _workspace;
    private readonly SessionMetadata _session;
    private readonly ToolContext _context;

    public WriteFileConfirmTokenTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloTicket_{Guid.NewGuid():N}");
        _bootstrapRoot = Path.Combine(Path.GetTempPath(), $"HaloTicketBs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_bootstrapRoot);
        _storageManager = StoragePathManager.Initialize(
            customBootstrapFilePath: Path.Combine(_bootstrapRoot, "bootstrap.json"),
            customDefaultDataRoot: _tempRoot,
            customFallbackDataRoot: _tempRoot
        );
        _repository = new SessionRepository(_storageManager);
        _service = new WorkspaceSessionService(_repository);
        _registry = new ToolRegistry();
        _projectDir = Path.Combine(_tempRoot, "Projects", "Ticket");
        Directory.CreateDirectory(_projectDir);
        _workspace = _service
            .AddOrUpdateWorkspaceAsync(_projectDir, "ticket")
            .GetAwaiter()
            .GetResult();
        _session = _service.CreateSessionAsync(_workspace.Id, "t").GetAwaiter().GetResult();
        _context = new ToolContext
        {
            WorkspaceRoot = _projectDir,
            WorkspaceId = _workspace.Id,
            SessionId = _session.Id,
            DataRoot = _tempRoot
        };
        PendingOverwriteStore.ClearForTests();
    }

    public void Dispose()
    {
        try
        {
            PendingOverwriteStore.ClearForTests();
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
            if (Directory.Exists(_bootstrapRoot))
                Directory.Delete(_bootstrapRoot, recursive: true);
        }
        catch { }
    }

    [Fact(DisplayName = "票据重放成功：内容==快照且备份旧字节")]
    public async Task Replay_Succeeds_And_BackupMatchesOld()
    {
        const string f = "ticket-ok.txt";
        File.WriteAllText(Abs(f), "old-content-line\n", new UTF8Encoding(false));
        byte[] oldBytes = File.ReadAllBytes(Abs(f));

        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"new-content-line\\n\"}"
        );
        Assert.False(denied.Success);
        Assert.StartsWith("NEED_CONFIRM_OVERWRITE", denied.Error ?? string.Empty);
        string token = ExtractToken(denied);
        Assert.StartsWith(PendingOverwriteStore.TokenPrefix, token);

        var ok = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("new-content-line\n", File.ReadAllText(Abs(f), Encoding.UTF8));
        string? bakDir = FindBackupDir();
        Assert.NotNull(bakDir);
        string[] baks = Directory.GetFiles(bakDir!, "*.bak");
        Assert.Contains(baks, b => File.ReadAllBytes(b).SequenceEqual(oldBytes));
    }

    [Fact(DisplayName = "一次性即焚：同 token 第二次必 CONFIRM_TOKEN_INVALID")]
    public async Task Replay_SecondUse_Rejected()
    {
        const string f = "ticket-once.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"new\\n\"}"
        );
        string token = ExtractToken(denied);
        var ok = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.True(ok.Success, ok.Error);
        var again = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.False(again.Success);
        Assert.StartsWith("CONFIRM_TOKEN_INVALID", again.Error ?? string.Empty);
        Assert.Equal("new\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "文件变化作废：重放必 EXPECTED_HASH_MISMATCH 且不附新票据")]
    public async Task Replay_FileChanged_Rejects_WithoutNewTicket()
    {
        const string f = "ticket-stale.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"new\\n\"}"
        );
        string token = ExtractToken(denied);
        File.WriteAllText(Abs(f), "evil-external\n", new UTF8Encoding(false));
        var r = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.False(r.Success);
        Assert.StartsWith("EXPECTED_HASH_MISMATCH", r.Error ?? string.Empty);
        Assert.DoesNotContain("confirm_token", r.ErrorPayloadJson ?? string.Empty);
        Assert.Equal("evil-external\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "跨会话冒用：S2 凭 S1 票据确认被拒且 S1 票据仍在")]
    public async Task Replay_CrossSession_Rejected_And_OriginalKept()
    {
        const string f = "ticket-cross.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"new\\n\"}"
        );
        string token = ExtractToken(denied);
        var otherCtx = new ToolContext
        {
            WorkspaceRoot = _projectDir,
            WorkspaceId = _workspace.Id,
            SessionId = _session.Id + "-other",
            DataRoot = _tempRoot
        };
        var bad = await _registry.DispatchAsync(
            new ToolCallDto(
                "call_" + Guid.NewGuid().ToString("N"),
                "write_file",
                "{\"file_path\":\""
                    + f
                    + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                    + token
                    + "\"}"
            ),
            otherCtx
        );
        Assert.False(bad.Success);
        Assert.StartsWith("CONFIRM_TOKEN_INVALID", bad.Error ?? string.Empty);

        var ok = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("new\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "跨文件冒用：A 票据 + B 路径必 CONFIRM_TOKEN_MISMATCH")]
    public async Task Replay_CrossFile_Mismatch()
    {
        File.WriteAllText(Abs("file-a.txt"), "old-a\n", new UTF8Encoding(false));
        File.WriteAllText(Abs("file-b.txt"), "old-b\n", new UTF8Encoding(false));
        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"file-a.txt\",\"content\":\"new-a\\n\"}"
        );
        string token = ExtractToken(denied);
        var r = await CallRaw(
            "write_file",
            "{\"file_path\":\"file-b.txt\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.False(r.Success);
        Assert.StartsWith("CONFIRM_TOKEN_MISMATCH", r.Error ?? string.Empty);
        Assert.Equal("old-a\n", File.ReadAllText(Abs("file-a.txt"), Encoding.UTF8));
        Assert.Equal("old-b\n", File.ReadAllText(Abs("file-b.txt"), Encoding.UTF8));
    }

    [Fact(DisplayName = "dry_run 预览不烧票：预览后真写仍成功")]
    public async Task Replay_DryRun_DoesNotBurnTicket()
    {
        const string f = "ticket-dry.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var denied = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"new\\n\"}"
        );
        string token = ExtractToken(denied);
        var preview = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\",\"dry_run\":true}"
        );
        Assert.True(preview.Success, preview.Error ?? preview.Output);
        var ok = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + token
                + "\"}"
        );
        Assert.True(ok.Success, ok.Error);
        Assert.Equal("new\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "空串不误判：content:\"\" + flag 直接成功不消费票据")]
    public async Task EmptyContent_WithFlag_Succeeds_WithoutTicket()
    {
        const string f = "ticket-empty.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var r = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"content\":\"\",\"allow_overwrite\":true}"
        );
        Assert.True(r.Success, r.Error);
        Assert.Equal(string.Empty, File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "缺 content 无 token 仍拒：MISSING_REQUIRED_PARAM")]
    public async Task MissingContent_WithoutToken_Rejected()
    {
        var r = await CallRaw("write_file", "{\"file_path\":\"nope-missing.txt\"}");
        Assert.False(r.Success);
        Assert.StartsWith("MISSING_REQUIRED_PARAM", r.Error ?? string.Empty);
    }

    [Fact(DisplayName = "成功落盘清残票：同文件旧票据必失效")]
    public async Task Success_Clears_StaleTickets_OfSameFile()
    {
        const string f = "ticket-stale2.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var d1 = await CallRaw("write_file", "{\"file_path\":\"" + f + "\",\"content\":\"v1\\n\"}");
        string t1 = ExtractToken(d1);
        var d2 = await CallRaw("write_file", "{\"file_path\":\"" + f + "\",\"content\":\"v2\\n\"}");
        string t2 = ExtractToken(d2);
        var ok = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + t2
                + "\"}"
        );
        Assert.True(ok.Success, ok.Error);
        var stale = await CallRaw(
            "write_file",
            "{\"file_path\":\""
                + f
                + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                + t1
                + "\"}"
        );
        Assert.False(stale.Success);
        Assert.StartsWith("CONFIRM_TOKEN_INVALID", stale.Error ?? string.Empty);
        Assert.Equal("v2\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "过期票据确认必 CONFIRM_TOKEN_EXPIRED 且文件不变")]
    public async Task Replay_Expired_Rejects()
    {
        int savedTtl = PendingOverwriteStore.DefaultTtlSec;
        PendingOverwriteStore.DefaultTtlSec = 1;
        try
        {
            const string f = "ticket-expire.txt";
            File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
            var denied = await CallRaw(
                "write_file",
                "{\"file_path\":\"" + f + "\",\"content\":\"new\\n\"}"
            );
            string token = ExtractToken(denied);
            await Task.Delay(1200);
            var r = await CallRaw(
                "write_file",
                "{\"file_path\":\""
                    + f
                    + "\",\"allow_overwrite\":true,\"confirm_token\":\""
                    + token
                    + "\"}"
            );
            Assert.False(r.Success);
            Assert.StartsWith("CONFIRM_TOKEN_EXPIRED", r.Error ?? string.Empty);
            Assert.Equal("old\n", File.ReadAllText(Abs(f), Encoding.UTF8));
        }
        finally
        {
            PendingOverwriteStore.DefaultTtlSec = savedTtl;
            PendingOverwriteStore.ClearForTests();
        }
    }

    [Fact(DisplayName = "容量淘汰：同会话第 21 张建票后首张已失效")]
    public async Task Replay_CapacityEvictsOldest()
    {
        int savedCap = PendingOverwriteStore.MaxPerSession;
        PendingOverwriteStore.MaxPerSession = 20;
        try
        {
            PendingOverwriteStore.ClearForTests();
            for (int i = 0; i < 20; i++)
            {
                File.WriteAllText(Abs($"cap-{i:D2}.txt"), "old\n", new UTF8Encoding(false));
            }
            var firstDenied = await CallRaw(
                "write_file",
                "{\"file_path\":\"cap-00.txt\",\"content\":\"new\\n\"}"
            );
            string firstToken = ExtractToken(firstDenied);
            for (int i = 1; i < 20; i++)
            {
                await CallRaw(
                    "write_file",
                    "{\"file_path\":\"cap-" + i.ToString("D2") + ".txt\",\"content\":\"new\\n\"}"
                );
            }
            File.WriteAllText(Abs("cap-20.txt"), "old\n", new UTF8Encoding(false));
            var lastDenied = await CallRaw(
                "write_file",
                "{\"file_path\":\"cap-20.txt\",\"content\":\"new\\n\"}"
            );
            string lastToken = ExtractToken(lastDenied);
            var evicted = await CallRaw(
                "write_file",
                "{\"file_path\":\"cap-00.txt\",\"allow_overwrite\":true,\"confirm_token\":\""
                    + firstToken
                    + "\"}"
            );
            Assert.False(evicted.Success);
            Assert.StartsWith("CONFIRM_TOKEN_INVALID", evicted.Error ?? string.Empty);
            var ok = await CallRaw(
                "write_file",
                "{\"file_path\":\"cap-20.txt\",\"allow_overwrite\":true,\"confirm_token\":\""
                    + lastToken
                    + "\"}"
            );
            Assert.True(ok.Success, ok.Error);
        }
        finally
        {
            PendingOverwriteStore.MaxPerSession = savedCap;
            PendingOverwriteStore.ClearForTests();
        }
    }

    [Fact(DisplayName = "格式非法 token 直接 CONFIRM_TOKEN_INVALID 不碰字典")]
    public async Task Replay_MalformedToken_Rejected()
    {
        const string f = "ticket-malformed.txt";
        File.WriteAllText(Abs(f), "old\n", new UTF8Encoding(false));
        var r = await CallRaw(
            "write_file",
            "{\"file_path\":\"" + f + "\",\"allow_overwrite\":true,\"confirm_token\":\"bad-token\"}"
        );
        Assert.False(r.Success);
        Assert.StartsWith("CONFIRM_TOKEN_INVALID", r.Error ?? string.Empty);
        Assert.Equal("old\n", File.ReadAllText(Abs(f), Encoding.UTF8));
    }

    [Fact(DisplayName = "确认轮短调用 ArgumentsJson 长度 < 300 字符（30KB 正文对照）")]
    public void ShortCall_ArgumentsJson_Under300Chars()
    {
        string big = new string('x', 30 * 1024);
        string fullCall =
            "{\"file_path\":\"big.txt\",\"content\":\"" + big + "\",\"allow_overwrite\":true}";
        Assert.True(fullCall.Length > 30 * 1024);
        string shortCall =
            "{\"file_path\":\"big.txt\",\"allow_overwrite\":true,\"confirm_token\":\"wpend_0123456789abcdef\"}";
        Assert.True(shortCall.Length < 300, shortCall.Length.ToString());
    }

    private string Abs(string n) => Path.Combine(_projectDir, n);

    private Task<ToolResult> CallRaw(string name, string json) =>
        _registry.DispatchAsync(
            new ToolCallDto("call_" + Guid.NewGuid().ToString("N"), name, json),
            _context
        );

    private static string ExtractToken(ToolResult denied)
    {
        Assert.False(denied.Success);
        Assert.NotNull(denied.ErrorPayloadJson);
        using var doc = JsonDocument.Parse(denied.ErrorPayloadJson!);
        Assert.True(doc.RootElement.TryGetProperty("confirm_token", out var el));
        string token = el.GetString() ?? string.Empty;
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Contains(token, denied.Error ?? string.Empty);
        return token;
    }

    private string? FindBackupDir()
    {
        string dir = Path.Combine(_tempRoot, "backups", _workspace.Id, _session.Id);
        return Directory.Exists(dir) ? dir : null;
    }
}
