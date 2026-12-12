using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HaloAgent.Core.Models;

namespace Host.Desktop.Core.Models;

/// <summary>
/// need06：提示词配置 JSON 宽容解析。
/// 而 System.Text.Json 默认只认 ISO 8601，导致 Save 回传必炸。这是首个携带 DateTime 往返 JS Bridge 的 DTO，之前没暴露。
/// </summary>
public static class PromptJsonOptions
{
    public static readonly JsonSerializerOptions Lenient = CreateLenient();

    private static JsonSerializerOptions CreateLenient()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new LenientDateTimeConverter());
        return options;
    }

    public static PromptConfigDocument DeserializeConfigDocument(string json)
    {
        var doc = JsonSerializer.Deserialize<PromptConfigDocument>(json, Lenient);
        return doc ?? throw new JsonException("提示词配置 JSON 解析为空");
    }
}
