using System.Text.Json;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Plugins;

/// <summary>桥方法参数校验结果：合法时给出归一化 JSON，否则给出错误码与说明。</summary>
public sealed record PluginArgsValidation(bool Ok, string NormalizedJson, string? Error = null)
{
    public static PluginArgsValidation Valid(string json) => new(true, json);

    public static PluginArgsValidation Invalid(string error) => new(false, "{}", error);
}

/// <summary>
/// 桥方法参数校验（复用 DynamicSchemaParser 得到 required/类型声明，做轻量四步校验）。
/// 与工具校验同语义但独立，避免污染 ToolCallValidator 的全局静态 schema 表。
/// </summary>
public static class PluginMethodArgsValidator
{
    public static PluginArgsValidation Validate(string parametersJson, string? argsJson)
    {
        string raw = string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson!;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return PluginArgsValidation.Invalid("参数不是合法 JSON。");
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return PluginArgsValidation.Invalid("参数必须是 JSON 对象。");
            }

            var spec = DynamicSchemaParser.TryParseObjectSchema(parametersJson);
            if (spec != null)
            {
                foreach (string required in spec.Required)
                {
                    if (!doc.RootElement.TryGetProperty(required, out _))
                    {
                        return PluginArgsValidation.Invalid($"缺少必需参数 '{required}'。");
                    }
                }
            }
        }
        return PluginArgsValidation.Valid(raw);
    }
}
