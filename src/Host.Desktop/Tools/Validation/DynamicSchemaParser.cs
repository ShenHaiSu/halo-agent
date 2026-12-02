using System.Text.Json;

namespace Host.Desktop.Tools.Validation;

/// <summary>动态工具参数 schema 无法解析为合法顶层 object schema 时抛出（坏 schema 不入库）。</summary>
public sealed class PluginSchemaException : Exception
{
    public PluginSchemaException(string toolName, string? message = null)
        : base(message ?? $"工具 '{toolName}' 的参数 schema 不是合法的顶层 object schema。")
    {
        ToolName = toolName ?? string.Empty;
    }

    public string ToolName { get; }
}

/// <summary>
/// 把运行时工具（插件 / 外部能力）提供的 parametersJson 反向解析为校验器可消费的 ToolSchemaSpec。
/// 仅支持「顶层 object + properties + required + 基础类型（string/integer/number/boolean/array/object）」子集；
/// 无法安全解析的字段（$ref/oneOf/深层嵌套/未知类型）宽容降级为无约束类型，保证能力可用而不误伤。
/// 校验语义与内置工具完全一致（Parse → Shim → Required → Type/Enum/约束）。
/// </summary>
public static class DynamicSchemaParser
{
    private static readonly string[] UnsupportedCombinators = { "$ref", "oneOf", "anyOf", "allOf" };

    /// <summary>解析成功返回 spec；顶层非 object 或 JSON 非法时返回 null。</summary>
    public static ToolSchemaSpec? TryParseObjectSchema(string? json, string toolName = "")
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (
                root.TryGetProperty("type", out var typeEl)
                && (
                    typeEl.ValueKind != JsonValueKind.String
                    || !string.Equals(
                        typeEl.GetString(),
                        "object",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            )
            {
                return null;
            }

            // 组合式/引用 schema（$ref/oneOf/anyOf/allOf）不再丢弃整个工具：
            // 降级为「无约束透传 + required 保留」，打 IsDegraded 标记，校验只查 required 出现性。
            bool isDegraded = false;
            foreach (var key in UnsupportedCombinators)
            {
                if (root.TryGetProperty(key, out _))
                {
                    isDegraded = true;
                    break;
                }
            }

            // 远端显式 additionalProperties:false 才走严格未知字段失败；缺省视为宽容剥离。
            bool additionalPropertiesFalse = false;
            if (
                root.TryGetProperty("additionalProperties", out var apEl)
                && apEl.ValueKind == JsonValueKind.False
            )
            {
                additionalPropertiesFalse = true;
            }

            var required = new List<string>();
            if (
                root.TryGetProperty("required", out var reqEl)
                && reqEl.ValueKind == JsonValueKind.Array
            )
            {
                foreach (var r in reqEl.EnumerateArray())
                {
                    if (
                        r.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(r.GetString())
                        && !required.Contains(r.GetString()!, StringComparer.Ordinal)
                    )
                    {
                        required.Add(r.GetString()!);
                    }
                }
            }

            var props = new Dictionary<string, ToolParamSpec>(StringComparer.Ordinal);
            if (
                root.TryGetProperty("properties", out var propsEl)
                && propsEl.ValueKind == JsonValueKind.Object
            )
            {
                foreach (var p in propsEl.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(p.Name))
                    {
                        props[p.Name] = ParseParam(p.Name, p.Value);
                    }
                }
            }

            return new ToolSchemaSpec
            {
                ToolName = toolName ?? string.Empty,
                Required = required.ToArray(),
                Params = props,
                IsDegraded = isDegraded,
                AdditionalPropertiesFalse = additionalPropertiesFalse,
            };
        }
        catch
        {
            return null;
        }
    }

    private static ToolParamSpec ParseParam(string name, JsonElement el)
    {
        string type = "string";
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == JsonValueKind.String)
            {
                type = t.GetString() ?? "string";
            }
        }

        // CheckField 无 "number" 分支（不校验值类型）；未知/嵌套类型统一降级到 "number" 宽容放行，
        // 只保留 required 的「出现与否」校验，避免误伤插件的复杂参数。
        string normalized = type.ToLowerInvariant() switch
        {
            "string" => "string",
            "integer" => "integer",
            "boolean" => "boolean",
            "array" => "array",
            "object" => "object",
            _ => "number",
        };

        string[]? enums = null;
        if (
            el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty("enum", out var enumEl)
            && enumEl.ValueKind == JsonValueKind.Array
        )
        {
            var list = new List<string>();
            foreach (var e in enumEl.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.String)
                {
                    list.Add(e.GetString() ?? string.Empty);
                }
            }
            if (list.Count > 0)
            {
                enums = list.ToArray();
            }
        }

        return new ToolParamSpec
        {
            Name = name,
            Type = normalized,
            EnumValues = enums,
            MinLength = ReadInt(el, "minLength"),
            MaxLength = ReadInt(el, "maxLength"),
            Minimum = ReadLong(el, "minimum"),
            Maximum = ReadLong(el, "maximum"),
        };
    }

    private static int? ReadInt(JsonElement el, string key)
    {
        if (
            el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt32(out int n)
        )
        {
            return n;
        }
        return null;
    }

    private static long? ReadLong(JsonElement el, string key)
    {
        if (
            el.ValueKind == JsonValueKind.Object
            && el.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt64(out long n)
        )
        {
            return n;
        }
        return null;
    }
}
