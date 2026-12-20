using System.Text.Json;
using HaloAgent.Infrastructure.Storage;

namespace HaloAgent.Services.Roleplay;

/// <summary>恢复前的 fail-closed 校验，全部在写新会话之前完成。</summary>
public static class RoleplaySnapshotValidator
{
    private static readonly JsonSerializerOptions JsonOptions =
        new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            WriteIndented = false,
        };

    private static readonly HashSet<string> StateFields =
        new(StringComparer.Ordinal)
        {
            "worldbook",
            "events",
            "setupComplete",
            "cardLocked",
            "activeCardId",
            "cardFingerprint",
            "sourceSessionId",
            "sourceTurnId",
            "providerId",
            "modelId",
        };

    private static readonly HashSet<string> WorldbookFields =
        new(StringComparer.Ordinal)
        {
            "entryId",
            "key",
            "content",
            "enabled",
            "order",
            "version",
            "source",
            "cardId",
            "updatedUtc",
        };

    private static readonly HashSet<string> EventFields =
        new(StringComparer.Ordinal)
        {
            "eventId",
            "happenedUtc",
            "seq",
            "summary",
            "tag",
            "source",
            "originTurnId",
            "originCallId",
        };

    public static bool TryValidate(
        RoleplaySnapshotRecord snapshot,
        string? expectedSessionId,
        out RoleplaySnapshotState? state,
        out string? error
    )
    {
        state = null;
        error = null;
        if (snapshot == null)
        {
            error = "快照不可为空";
            return false;
        }
        if (
            !IsIdentifier(snapshot.SnapshotId, 256)
            || !IsIdentifier(snapshot.SessionId, 256)
            || !IsIdentifier(snapshot.TurnId, 512)
            || (
                expectedSessionId != null
                && !string.Equals(snapshot.SessionId, expectedSessionId, StringComparison.Ordinal)
            )
        )
        {
            error = "快照身份或会话绑定无效";
            return false;
        }
        if (snapshot.SchemaVersion != RoleplaySnapshotCodec.CurrentSchemaVersion)
        {
            error = "快照 schema_version 不受支持";
            return false;
        }
        if (
            !string.Equals(snapshot.Kind, "baseline", StringComparison.Ordinal)
            && !string.Equals(snapshot.Kind, "turn_end", StringComparison.Ordinal)
            && !string.Equals(snapshot.Kind, "branch_baseline", StringComparison.Ordinal)
        )
        {
            error = "快照 kind 非法";
            return false;
        }
        if (
            (
                string.Equals(snapshot.Kind, "turn_end", StringComparison.Ordinal)
                && snapshot.SnapshotSeq < 1
            )
            || (
                !string.Equals(snapshot.Kind, "turn_end", StringComparison.Ordinal)
                && snapshot.SnapshotSeq != 0
            )
        )
        {
            error = "快照 seq 与 kind 不一致";
            return false;
        }
        if (!IsSha256(snapshot.ContentHash))
        {
            error = "快照 content_hash 格式无效";
            return false;
        }

        string expectedHash = RoleplaySnapshotCodec.ComputeContentHash(snapshot);
        if (!string.Equals(snapshot.ContentHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            error = "快照 content_hash 校验失败";
            return false;
        }

        try
        {
            using JsonDocument stateDocument = JsonDocument.Parse(snapshot.StateJson);
            if (
                stateDocument.RootElement.ValueKind != JsonValueKind.Object
                || !HasOnlyFields(stateDocument.RootElement, StateFields)
                || !HasProperty(stateDocument.RootElement, "worldbook")
                || !HasProperty(stateDocument.RootElement, "events")
            )
            {
                error = "state_json 字段白名单校验失败";
                return false;
            }
            state = JsonSerializer.Deserialize<RoleplaySnapshotState>(
                snapshot.StateJson,
                JsonOptions
            );
            if (state == null || state.Worldbook == null || state.Events == null)
            {
                error = "state_json 无法反序列化";
                return false;
            }

            List<RoleplaySnapshotWorldbookItem>? columnWorldbook = JsonSerializer.Deserialize<
                List<RoleplaySnapshotWorldbookItem>
            >(snapshot.WorldbookJson, JsonOptions);
            List<RoleplaySnapshotEventItem>? columnEvents = JsonSerializer.Deserialize<
                List<RoleplaySnapshotEventItem>
            >(snapshot.EventsJson, JsonOptions);
            if (columnWorldbook == null || columnEvents == null)
            {
                error = "快照世界书/事件 JSON 无法反序列化";
                return false;
            }
            using (JsonDocument worldbookDocument = JsonDocument.Parse(snapshot.WorldbookJson))
            {
                if (!IsArrayWithOnlyFields(worldbookDocument.RootElement, WorldbookFields))
                {
                    error = "worldbook_json 字段白名单校验失败";
                    return false;
                }
            }
            using (JsonDocument eventsDocument = JsonDocument.Parse(snapshot.EventsJson))
            {
                if (!IsArrayWithOnlyFields(eventsDocument.RootElement, EventFields))
                {
                    error = "events_json 字段白名单校验失败";
                    return false;
                }
            }
            if (
                !string.Equals(
                    JsonSerializer.Serialize(columnWorldbook, JsonOptions),
                    JsonSerializer.Serialize(state.Worldbook, JsonOptions),
                    StringComparison.Ordinal
                )
                || !string.Equals(
                    JsonSerializer.Serialize(columnEvents, JsonOptions),
                    JsonSerializer.Serialize(state.Events, JsonOptions),
                    StringComparison.Ordinal
                )
            )
            {
                error = "快照世界书/事件与 state_json不一致";
                return false;
            }

            if (
                !ValidateWorldbook(state.Worldbook, out error)
                || !ValidateEvents(state.Events, out error)
            )
            {
                return false;
            }
            bool hasCardLocked = HasProperty(stateDocument.RootElement, "cardLocked");
            bool hasProviderId = HasProperty(stateDocument.RootElement, "providerId");
            bool hasModelId = HasProperty(stateDocument.RootElement, "modelId");
            bool hasSourceSessionId = HasProperty(stateDocument.RootElement, "sourceSessionId");
            bool hasSourceTurnId = HasProperty(stateDocument.RootElement, "sourceTurnId");
            bool branchBaseline = string.Equals(
                snapshot.Kind,
                "branch_baseline",
                StringComparison.Ordinal
            );
            if (
                state.SetupComplete != snapshot.SetupComplete
                || !string.Equals(
                    state.ActiveCardId,
                    snapshot.ActiveCardId,
                    StringComparison.Ordinal
                )
                || (hasCardLocked && state.CardLocked != snapshot.CardLocked)
                || (!hasCardLocked && snapshot.CardLocked)
                || (
                    hasProviderId
                    && !string.Equals(
                        state.ProviderId,
                        snapshot.ProviderId,
                        StringComparison.Ordinal
                    )
                )
                || (!hasProviderId && !string.IsNullOrEmpty(snapshot.ProviderId))
                || (
                    hasModelId
                    && !string.Equals(state.ModelId, snapshot.ModelId, StringComparison.Ordinal)
                )
                || (!hasModelId && !string.IsNullOrEmpty(snapshot.ModelId))
                || (
                    hasSourceSessionId
                    && !branchBaseline
                    && !string.Equals(
                        state.SourceSessionId,
                        snapshot.SessionId,
                        StringComparison.Ordinal
                    )
                )
                || (
                    hasSourceTurnId
                    && !branchBaseline
                    && !string.Equals(state.SourceTurnId, snapshot.TurnId, StringComparison.Ordinal)
                )
                || (
                    branchBaseline
                    && (state.SourceSessionId == null) != (state.SourceTurnId == null)
                )
            )
            {
                error = "快照列与 state_json 状态不一致";
                return false;
            }
            if (!string.IsNullOrEmpty(state.CardFingerprint) && !IsSha256(state.CardFingerprint))
            {
                error = "角色卡 fingerprint 格式无效";
                return false;
            }
            if (
                RoleplayToolArgumentGuard.ContainsInjectionMarker(snapshot.StateJson)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(snapshot.WorldbookJson)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(snapshot.EventsJson)
            )
            {
                error = "快照内容命中注入标记";
                return false;
            }
            return true;
        }
        catch (Exception ex)
            when (ex is JsonException or InvalidOperationException or FormatException)
        {
            error = "快照 JSON 校验失败：" + ex.Message;
            state = null;
            return false;
        }
    }

    private static bool ValidateWorldbook(
        IReadOnlyList<RoleplaySnapshotWorldbookItem> items,
        out string? error
    )
    {
        error = null;
        foreach (RoleplaySnapshotWorldbookItem item in items)
        {
            if (
                !IsIdentifier(item.EntryId, 256)
                || string.IsNullOrWhiteSpace(item.Key)
                || item.Key.Length > 64
                || string.IsNullOrEmpty(item.Content)
                || item.Content.Length > 2000
                || item.Order < 0
                || item.Version < 1
                || !IsOptionalIdentifier(item.CardId, 256)
                || !IsOptionalIdentifier(item.Source, 256)
            )
            {
                error = "世界书字段长度或数值越界";
                return false;
            }
            if (
                RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Key)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Content)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Source)
            )
            {
                error = "世界书内容命中注入标记";
                return false;
            }
        }
        return true;
    }

    private static bool ValidateEvents(
        IReadOnlyList<RoleplaySnapshotEventItem> items,
        out string? error
    )
    {
        error = null;
        long previous = 0;
        foreach (RoleplaySnapshotEventItem item in items)
        {
            if (
                item.Seq <= previous
                || string.IsNullOrWhiteSpace(item.Summary)
                || item.Summary.Length > 500
                || (item.Tag != null && item.Tag.Length > 32)
                || !IsOptionalIdentifier(item.EventId, 256)
                || !IsOptionalIdentifier(item.Source, 256)
                || !IsOptionalIdentifier(item.OriginTurnId, 512)
                || !IsOptionalIdentifier(item.OriginCallId, 256)
            )
            {
                error = "事件 seq 必须严格递增，或字段长度越界";
                return false;
            }
            previous = item.Seq;
            if (
                RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Summary)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Tag)
                || RoleplayToolArgumentGuard.ContainsInjectionMarker(item.Source)
            )
            {
                error = "事件内容命中注入标记";
                return false;
            }
        }
        return true;
    }

    private static bool IsArrayWithOnlyFields(JsonElement element, HashSet<string> allowed)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !HasOnlyFields(item, allowed))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasOnlyFields(JsonElement element, HashSet<string> allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out _);

    private static bool IsIdentifier(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && value.IndexOf('\0') < 0;

    private static bool IsOptionalIdentifier(string? value, int maxLength) =>
        value == null || (value.Length <= maxLength && value.IndexOf('\0') < 0);

    private static bool IsSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }
        foreach (char character in value)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }
        return true;
    }
}
