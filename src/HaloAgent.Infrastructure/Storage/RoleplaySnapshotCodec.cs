using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HaloAgent.Infrastructure.Storage;

/// <summary>快照行的只读表达，用于校验与恢复，不参与 schema 变更。</summary>
public sealed record RoleplaySnapshotRecord
{
    public string SnapshotId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string TurnId { get; init; } = string.Empty;
    public long SnapshotSeq { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string? SourceSnapshotId { get; init; }
    public string? ContentHash { get; init; }
    public string WorldbookJson { get; init; } = "[]";
    public string EventsJson { get; init; } = "[]";
    public string StateJson { get; init; } = "{}";
    public string? ActiveCardId { get; init; }
    public bool CardLocked { get; init; }
    public bool SetupComplete { get; init; }
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public int SchemaVersion { get; init; } = RoleplaySnapshotCodec.CurrentSchemaVersion;
    public string CreatedUtc { get; init; } = string.Empty;
}

/// <summary>快照完整性与卡基线指纹的确定性算法。</summary>
public static class RoleplaySnapshotCodec
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, };

    public static string NewSnapshotId() => "snap_" + Guid.NewGuid().ToString("N");

    public static string NewSessionId() => "rp_" + Guid.NewGuid().ToString("N");

    public static string ComputeContentHash(RoleplaySnapshotRecord snapshot)
    {
        if (snapshot == null)
        {
            throw new ArgumentNullException(nameof(snapshot));
        }

        var payload = new SnapshotHashPayload(
            snapshot.SnapshotId,
            snapshot.SessionId,
            snapshot.TurnId,
            snapshot.SnapshotSeq,
            snapshot.Kind,
            snapshot.SourceSnapshotId,
            snapshot.WorldbookJson,
            snapshot.EventsJson,
            snapshot.StateJson,
            snapshot.ActiveCardId,
            snapshot.CardLocked,
            snapshot.SetupComplete,
            snapshot.ProviderId,
            snapshot.ModelId,
            snapshot.SchemaVersion,
            snapshot.CreatedUtc
        );
        return ComputeChecksum(JsonSerializer.Serialize(payload, JsonOptions));
    }

    public static string ComputeCardFingerprint(
        string cardId,
        string? name,
        string? description,
        string? personality,
        string? scenario,
        string? firstMessage,
        string? exampleDialogue,
        string? sourceKind,
        string? sourceBlobRef
    )
    {
        var payload = new CardFingerprintPayload(
            cardId,
            name,
            description,
            personality,
            scenario,
            firstMessage,
            exampleDialogue,
            sourceKind,
            sourceBlobRef
        );
        return ComputeChecksum(JsonSerializer.Serialize(payload, JsonOptions));
    }

    public static string ComputeChecksum(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload ?? string.Empty)));

    private sealed record SnapshotHashPayload(
        string SnapshotId,
        string SessionId,
        string TurnId,
        long SnapshotSeq,
        string Kind,
        string? SourceSnapshotId,
        string WorldbookJson,
        string EventsJson,
        string StateJson,
        string? ActiveCardId,
        bool CardLocked,
        bool SetupComplete,
        string? ProviderId,
        string? ModelId,
        int SchemaVersion,
        string CreatedUtc
    );

    private sealed record CardFingerprintPayload(
        string CardId,
        string? Name,
        string? Description,
        string? Personality,
        string? Scenario,
        string? FirstMessage,
        string? ExampleDialogue,
        string? SourceKind,
        string? SourceBlobRef
    );
}
