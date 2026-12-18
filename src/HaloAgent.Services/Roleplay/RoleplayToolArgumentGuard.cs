using System.Text.Json;
using HaloAgent.Bridge.Contracts;
using HaloAgent.Tools;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域工具参数的统一 fail-closed 守卫：解析 JSON、拒绝未知/禁字段、校验长度与范围。
/// 任何解析异常都转成带结构化错误码的失败结果，绝不自愈放行。
/// </summary>
internal static class RoleplayToolArgumentGuard
{
    private static readonly JsonSerializerOptions PayloadOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, };

    /// <summary>按 camelCase 确定性序列化回执载荷。</summary>
    internal static string ToJson<T>(T value) => JsonSerializer.Serialize(value, PayloadOptions);

    private static readonly HashSet<string> ForbiddenExact =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "path",
            "workspace_id",
            "session_id",
            "sql",
            "scope",
            "space_instance_id",
            "source",
            "version",
            "turn_id",
            "call_id",
            "setup_complete",
            "card_locked",
            "provider_id",
            "model_id",
            "order",
            "order_no",
            "updated_utc",
            "created_utc",
            "seq",
            "event_id",
            "happened_utc",
            "snapshot_id",
            "snapshot_seq",
            "schema_version",
            "content_hash",
            "origin_turn_id",
            "origin_call_id",
        };

    /// <summary>禁字段判定：精确黑名单 + origin_*/snapshot* 前缀。</summary>
    internal static bool IsForbidden(string name) =>
        ForbiddenExact.Contains(name)
        || name.StartsWith("origin_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("snapshot", StringComparison.OrdinalIgnoreCase);

    internal static ToolResult FailParam(string message) =>
        ToolResult.FailCode(HaloErrorCodes.RoleplayToolParamDenied, message);

    internal static ToolResult FailField(string message) =>
        ToolResult.FailCode(HaloErrorCodes.RoleplayFieldNotWritable, message);

    /// <summary>
    /// 解析参数对象并做白名单/禁字段扫描。返回的 JsonElement 已 Clone，脱离 JsonDocument 仍可用。
    /// </summary>
    internal static bool TryParse(
        string argumentsJson,
        IReadOnlyCollection<string> allowedNames,
        out Dictionary<string, JsonElement> props,
        out ToolResult? failure
    )
    {
        props = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        failure = null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson
            );
        }
        catch (JsonException ex)
        {
            failure = FailParam("参数 JSON 解析失败：" + ex.Message);
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                failure = FailParam("参数必须是 JSON 对象");
                return false;
            }

            var allowed = new HashSet<string>(allowedNames, StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (IsForbidden(prop.Name))
                {
                    failure = FailField("字段不可写或已禁用：" + prop.Name);
                    return false;
                }
                if (!allowed.Contains(prop.Name))
                {
                    failure = FailParam("未知参数：" + prop.Name);
                    return false;
                }
                props[prop.Name] = prop.Value.Clone();
            }
            return true;
        }
    }

    internal static bool TryString(
        Dictionary<string, JsonElement> props,
        string key,
        bool required,
        int minLength,
        int maxLength,
        out string? value,
        out ToolResult? failure
    )
    {
        value = null;
        failure = null;
        if (!props.TryGetValue(key, out JsonElement el))
        {
            if (required)
            {
                failure = FailParam(key + " 为必填字段");
                return false;
            }
            return true;
        }
        if (el.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                failure = FailParam(key + " 不可为空");
                return false;
            }
            return true;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            failure = FailParam(key + " 必须是字符串");
            return false;
        }
        string text = el.GetString() ?? string.Empty;
        if (text.Length < minLength || text.Length > maxLength)
        {
            failure = FailParam(key + " 长度须在 " + minLength + ".." + maxLength + " 之间");
            return false;
        }
        value = text;
        return true;
    }

    internal static bool TryLong(
        Dictionary<string, JsonElement> props,
        string key,
        long minimum,
        long maximum,
        out long value,
        out ToolResult? failure
    )
    {
        value = 0;
        failure = null;
        if (!props.TryGetValue(key, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out value))
        {
            failure = FailParam(key + " 必须是整数");
            return false;
        }
        if (value < minimum || value > maximum)
        {
            failure = FailParam(key + " 须在 " + minimum + ".." + maximum + " 之间");
            return false;
        }
        return true;
    }

    internal static bool TryInt(
        Dictionary<string, JsonElement> props,
        string key,
        int minimum,
        int maximum,
        out int value,
        out ToolResult? failure
    )
    {
        value = 0;
        failure = null;
        if (!props.TryGetValue(key, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out value))
        {
            failure = FailParam(key + " 必须是整数");
            return false;
        }
        if (value < minimum || value > maximum)
        {
            failure = FailParam(key + " 须在 " + minimum + ".." + maximum + " 之间");
            return false;
        }
        return true;
    }

    internal static bool TryBool(
        Dictionary<string, JsonElement> props,
        string key,
        out bool value,
        out ToolResult? failure
    )
    {
        value = false;
        failure = null;
        if (!props.TryGetValue(key, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        if (el.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }
        failure = FailParam(key + " 必须是布尔值");
        return false;
    }
}
