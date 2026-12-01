#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Host.Desktop.Tools.BuiltIn;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>一次性覆写确认票据池：生命周期 + 容量 + TTL + 并发即焚。</summary>
[Collection("Serial-Ticket")]
public sealed class PendingOverwriteStoreTests
{
    private const string WsRoot = "C:\\ws";
    private const string WsId = "w-ticket";
    private const string SessA = "s-ticket-a";
    private const string SessB = "s-ticket-b";

    public PendingOverwriteStoreTests()
    {
        PendingOverwriteStore.ClearForTests();
    }

    [Fact(DisplayName = "票据一次成功、第二次同 id 必失败")]
    public void ConsumeOnce_SecondFails()
    {
        var entry = PendingOverwriteStore.TryCreate(
            SessA,
            WsId,
            WsRoot,
            "a/b.txt",
            "new-body",
            "hash-old"
        );
        Assert.StartsWith(PendingOverwriteStore.TokenPrefix, entry.ConfirmToken);
        Assert.Equal(1, PendingOverwriteStore.Count);

        var (ok, got) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId);
        Assert.Equal(PendingConsumeOutcome.Consumed, ok);
        Assert.NotNull(got);
        Assert.Equal("new-body", got!.Content);

        var (again, _) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId);
        Assert.Equal(PendingConsumeOutcome.NotFound, again);
        Assert.Equal(0, PendingOverwriteStore.Count);
    }

    [Fact(DisplayName = "过期票据返回过期码并已移除")]
    public async Task ExpiredToken_ReturnsExpired_AndRemoved()
    {
        int savedTtl = PendingOverwriteStore.DefaultTtlSec;
        PendingOverwriteStore.DefaultTtlSec = 1;
        try
        {
            var entry = PendingOverwriteStore.TryCreate(
                SessA,
                WsId,
                WsRoot,
                "expire.txt",
                "body",
                "hash"
            );
            await Task.Delay(1200);
            var (outcome, _) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId);
            Assert.Equal(PendingConsumeOutcome.Expired, outcome);
            Assert.Equal(0, PendingOverwriteStore.Count);
            Assert.Equal(0, PendingOverwriteStore.SweepExpired());
        }
        finally
        {
            PendingOverwriteStore.DefaultTtlSec = savedTtl;
            PendingOverwriteStore.ClearForTests();
        }
    }

    [Fact(DisplayName = "同会话 21 张票据最早被淘汰、计数恒<=20")]
    public void CapacityEvictsOldest()
    {
        int savedCap = PendingOverwriteStore.MaxPerSession;
        PendingOverwriteStore.MaxPerSession = 20;
        try
        {
            PendingOverwriteStore.ClearForTests();
            var first = PendingOverwriteStore.TryCreate(
                SessA,
                WsId,
                WsRoot,
                "file-00.txt",
                "body-00",
                "hash-00"
            );
            var rest = new List<PendingOverwriteStore.PendingOverwrite>();
            for (int i = 1; i < 21; i++)
            {
                rest.Add(
                    PendingOverwriteStore.TryCreate(
                        SessA,
                        WsId,
                        WsRoot,
                        $"file-{i:D2}.txt",
                        $"body-{i:D2}",
                        $"hash-{i:D2}"
                    )
                );
            }

            Assert.True(PendingOverwriteStore.Count <= 20);
            var (evicted, _) = PendingOverwriteStore.TryConsume(first.ConfirmToken, SessA, WsId);
            Assert.Equal(PendingConsumeOutcome.NotFound, evicted);
            var last = rest[^1];
            var (ok, _) = PendingOverwriteStore.TryConsume(last.ConfirmToken, SessA, WsId);
            Assert.Equal(PendingConsumeOutcome.Consumed, ok);
        }
        finally
        {
            PendingOverwriteStore.MaxPerSession = savedCap;
            PendingOverwriteStore.ClearForTests();
        }
    }

    [Fact(DisplayName = "跨会话冒用失败且不删除原票据")]
    public void CrossSession_ReuseRejected_AndOriginalKept()
    {
        var entry = PendingOverwriteStore.TryCreate(
            SessA,
            WsId,
            WsRoot,
            "shared.txt",
            "body",
            "hash"
        );
        var (bad, _) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessB, WsId);
        Assert.Equal(PendingConsumeOutcome.SessionMismatch, bad);
        Assert.Equal(1, PendingOverwriteStore.Count);

        var (ok, _) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId);
        Assert.Equal(PendingConsumeOutcome.Consumed, ok);
    }

    [Fact(DisplayName = "文件他路写入后同路径残票被清")]
    public void InvalidateByFile_ClearsSamePathTickets()
    {
        var entry = PendingOverwriteStore.TryCreate(
            SessA,
            WsId,
            WsRoot,
            "stale.txt",
            "body",
            "hash"
        );
        PendingOverwriteStore.InvalidateByFile(entry.AbsolutePath);
        var (outcome, _) = PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId);
        Assert.Equal(PendingConsumeOutcome.NotFound, outcome);
    }

    [Fact(DisplayName = "同票据双线程同时确认恰一个成功")]
    public async Task ConcurrentConsume_ExactlyOneWins()
    {
        var entry = PendingOverwriteStore.TryCreate(
            SessA,
            WsId,
            WsRoot,
            "race.txt",
            "body",
            "hash"
        );
        var t1 = Task.Run(() => PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId));
        var t2 = Task.Run(() => PendingOverwriteStore.TryConsume(entry.ConfirmToken, SessA, WsId));
        var results = await Task.WhenAll(t1, t2);
        int wins = results.Count(r => r.Outcome == PendingConsumeOutcome.Consumed);
        Assert.Equal(1, wins);
    }
}
