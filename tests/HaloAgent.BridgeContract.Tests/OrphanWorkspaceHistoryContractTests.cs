using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Storage;
using Xunit;

namespace HaloAgent.BridgeContract.Tests;

/// <summary>孤儿历史库扫描 DTO 的桥契约：小驼峰、字段冻结、零 PascalCase 键。</summary>
public sealed class OrphanWorkspaceHistoryContractTests
{
    [Fact]
    public void ScanResultSerializesInCompactCamelCase()
    {
        var result = new OrphanWorkspaceHistoryScanResult
        {
            Items = new[]
            {
                new OrphanWorkspaceHistoryItem
                {
                    WorkspaceId = "ws_0123456789",
                    DatabasePath = @"D:\Data\sessions\ws_0123456789\history.db",
                    SizeBytes = 4096,
                    DetectedAtUtc = "2026-12-25T00:00:00.0000000Z",
                    ConsecutiveFailureCount = 0,
                    ForceAlert = false
                }
            },
            Snoozes = new Dictionary<string, OrphanWorkspaceHistorySnoozeEntry>
            {
                ["ws_0123456789"] = new OrphanWorkspaceHistorySnoozeEntry
                {
                    SnoozedUntilUtc = "2027-01-01T00:00:00.0000000Z",
                    Days = 7
                }
            },
            ScannedAtUtc = "2026-12-25T00:00:01.0000000Z",
            SkippedReason = null
        };

        string json = JsonSerializer.Serialize(result, HaloJsonOptions.CompactCamelCase);

        Assert.Contains("\"items\":[{", json);
        Assert.Contains("\"workspaceId\":\"ws_0123456789\"", json);
        Assert.Contains("\"databasePath\":", json);
        Assert.Contains("\"sizeBytes\":4096", json);
        Assert.Contains("\"detectedAtUtc\":\"2026-12-25T00:00:00.0000000Z\"", json);
        Assert.Contains("\"consecutiveFailureCount\":0", json);
        Assert.Contains("\"forceAlert\":false", json);
        Assert.Contains("\"snoozes\":{\"ws_0123456789\":{", json);
        Assert.Contains("\"snoozedUntilUtc\":\"2027-01-01T00:00:00.0000000Z\"", json);
        Assert.Contains("\"days\":7", json);
        Assert.Contains("\"scannedAtUtc\":\"2026-12-25T00:00:01.0000000Z\"", json);
        Assert.Contains("\"skippedReason\":null", json);

        Assert.DoesNotContain("\"Items\"", json);
        Assert.DoesNotContain("\"WorkspaceId\"", json);
        Assert.DoesNotContain("\"DatabasePath\"", json);
        Assert.DoesNotContain("\"SizeBytes\"", json);
        Assert.DoesNotContain("\"DetectedAtUtc\"", json);
        Assert.DoesNotContain("\"ConsecutiveFailureCount\"", json);
        Assert.DoesNotContain("\"ForceAlert\"", json);
        Assert.DoesNotContain("\"Snoozes\"", json);
        Assert.DoesNotContain("\"SnoozedUntilUtc\"", json);
        Assert.DoesNotContain("\"Days\"", json);
        Assert.DoesNotContain("\"ScannedAtUtc\"", json);
        Assert.DoesNotContain("\"SkippedReason\"", json);
    }

    [Fact]
    public void EmptyScanResultKeepsFullShape()
    {
        string json = JsonSerializer.Serialize(
            new OrphanWorkspaceHistoryScanResult { ScannedAtUtc = "2026-12-25T00:00:00.0000000Z" },
            HaloJsonOptions.CompactCamelCase
        );

        Assert.Contains("\"items\":[]", json);
        Assert.Contains("\"snoozes\":{}", json);
        Assert.Contains("\"scannedAtUtc\":\"2026-12-25T00:00:00.0000000Z\"", json);
        Assert.Contains("\"skippedReason\":null", json);
    }

    [Fact]
    public void DeleteResultSerializesInCompactCamelCase()
    {
        var result = new OrphanWorkspaceHistoryDeleteResult
        {
            Deleted = false,
            AlreadyAbsent = false,
            WorkspaceId = "ws_0123456789",
            FailedPaths = new[] { @"D:\Data\sessions\ws_0123456789" },
            ConsecutiveFailureCount = 3,
            ForceAlert = true,
            ErrorCode = "SESSION_DELETE_FAILED",
            Message = "删除失败"
        };

        string json = JsonSerializer.Serialize(result, HaloJsonOptions.CompactCamelCase);

        Assert.Contains("\"deleted\":false", json);
        Assert.Contains("\"alreadyAbsent\":false", json);
        Assert.Contains("\"workspaceId\":\"ws_0123456789\"", json);
        Assert.Contains("\"failedPaths\":[", json);
        Assert.Contains("\"consecutiveFailureCount\":3", json);
        Assert.Contains("\"forceAlert\":true", json);
        Assert.Contains("\"errorCode\":\"SESSION_DELETE_FAILED\"", json);
        Assert.Contains("\"message\":\"删除失败\"", json);

        Assert.DoesNotContain("\"Deleted\"", json);
        Assert.DoesNotContain("\"AlreadyAbsent\"", json);
        Assert.DoesNotContain("\"WorkspaceId\"", json);
        Assert.DoesNotContain("\"FailedPaths\"", json);
        Assert.DoesNotContain("\"ConsecutiveFailureCount\"", json);
        Assert.DoesNotContain("\"ForceAlert\"", json);
        Assert.DoesNotContain("\"ErrorCode\"", json);
        Assert.DoesNotContain("\"Message\"", json);
    }

    [Fact]
    public void FailedDeleteEnvelopeKeepsFailureDetailsInCamelCase()
    {
        var result = new OrphanWorkspaceHistoryDeleteResult
        {
            WorkspaceId = "ws_0123456789",
            FailedPaths = new[] { @"D:\Data\sessions\ws_0123456789" },
            ConsecutiveFailureCount = 3,
            ForceAlert = true,
            ErrorCode = "SESSION_DELETE_FAILED",
            Message = "删除失败"
        };
        var envelope = new BridgeResponse<OrphanWorkspaceHistoryDeleteResult>
        {
            Ok = false,
            Code = result.ErrorCode,
            Message = result.Message,
            Data = result
        };

        string json = JsonSerializer.Serialize(envelope, HaloJsonOptions.CompactCamelCase);

        Assert.Contains("\"ok\":false", json);
        Assert.Contains("\"code\":\"SESSION_DELETE_FAILED\"", json);
        Assert.Contains("\"data\":{", json);
        Assert.Contains("\"failedPaths\":[", json);
        Assert.Contains("\"consecutiveFailureCount\":3", json);
        Assert.Contains("\"forceAlert\":true", json);
        Assert.Contains("\"errorCode\":\"SESSION_DELETE_FAILED\"", json);
        Assert.DoesNotContain("\"FailedPaths\"", json);
        Assert.DoesNotContain("\"ConsecutiveFailureCount\"", json);
        Assert.DoesNotContain("\"ForceAlert\"", json);
        Assert.DoesNotContain("\"ErrorCode\"", json);
    }

    [Fact]
    public void EmptyDeleteResultKeepsFullShape()
    {
        string json = JsonSerializer.Serialize(
            new OrphanWorkspaceHistoryDeleteResult(),
            HaloJsonOptions.CompactCamelCase
        );

        Assert.Contains("\"deleted\":false", json);
        Assert.Contains("\"alreadyAbsent\":false", json);
        Assert.Contains("\"workspaceId\":\"\"", json);
        Assert.Contains("\"failedPaths\":[]", json);
        Assert.Contains("\"consecutiveFailureCount\":0", json);
        Assert.Contains("\"forceAlert\":false", json);
        Assert.Contains("\"errorCode\":null", json);
        Assert.Contains("\"message\":null", json);
    }

    [Fact]
    public void SnoozeResultSerializesInCompactCamelCase()
    {
        var result = new OrphanWorkspaceHistorySnoozeResult
        {
            WorkspaceId = "ws_0123456789",
            Days = 7,
            SnoozedUntilUtc = "2027-01-01T00:00:00.0000000Z"
        };

        string json = JsonSerializer.Serialize(result, HaloJsonOptions.CompactCamelCase);

        Assert.Contains("\"workspaceId\":\"ws_0123456789\"", json);
        Assert.Contains("\"days\":7", json);
        Assert.Contains("\"snoozedUntilUtc\":\"2027-01-01T00:00:00.0000000Z\"", json);

        Assert.DoesNotContain("\"WorkspaceId\"", json);
        Assert.DoesNotContain("\"Days\"", json);
        Assert.DoesNotContain("\"SnoozedUntilUtc\"", json);
    }
}
