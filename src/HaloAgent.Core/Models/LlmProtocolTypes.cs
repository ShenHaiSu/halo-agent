using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaloAgent.Core.Models;

/// <summary>
/// 模型通信协议类型（严格对齐需求 #2 与 #7：chat -> /v1/chat/completions, resp -> /v1/responses）
/// </summary>
[JsonConverter(typeof(LlmProtocolTypeJsonConverter))]
public enum LlmProtocolType
{
    Chat = 0, // OpenAI Chat Completions 协议 (/v1/chat/completions)
    Resp = 1 // OpenAI Responses API 协议 (/v1/responses)
}

/// <summary>
/// 支持大小写无关的 "chat" / "resp" 字符串及 0 / 1 数值反序列化，默认输出小写 "chat" / "resp"
/// </summary>
public sealed class LlmProtocolTypeJsonConverter : JsonConverter<LlmProtocolType>
{
    public override LlmProtocolType Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? raw = reader.GetString()?.Trim().ToLowerInvariant();
            return raw switch
            {
                "resp" or "responses" or "response" => LlmProtocolType.Resp,
                _ => LlmProtocolType.Chat
            };
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return num == 1 ? LlmProtocolType.Resp : LlmProtocolType.Chat;
        }

        return LlmProtocolType.Chat;
    }

    public override void Write(
        Utf8JsonWriter writer,
        LlmProtocolType value,
        JsonSerializerOptions options
    )
    {
        writer.WriteStringValue(value == LlmProtocolType.Resp ? "resp" : "chat");
    }
}

/// <summary>
/// 正文通道思维链标签的转写模式。<c>Auto</c> 与 <c>On</c> 走同一条分流实现，
/// 区别只在语义声明：<c>Off</c> 是问题提供商的代码级回退开关。
/// </summary>
public enum ThinkTagMode
{
    Auto = 0,
    Off = 1,
    On = 2
}

/// <summary>
/// need09-03：视觉能力位默认值与归一化（前后端同构，见 docs/need09/03 §1.3）。
/// </summary>
public static class VisionDefaults
{
    /// <summary>默认每轮图片数（MaxImagesPerTurn=0 即此值，非无限）。</summary>
    public const int DefaultMaxImages = 4;

    /// <summary>每轮图片数上限（含 0 哨兵在内合法区间为 0..16）。</summary>
    public const int MaxAllowedImages = 16;
    public const string DefaultDetail = "high";

    /// <summary>
    /// S5 §4.2：历史图片盘（raw 聚合，十进制）。历史消息（当前 user 轮之前）的图片逆序扣减此盘，
    /// 调用方可下调不可上调（Math.Min 夹）。30M raw ≈ 40M base64，与参考 sidecar 的 40M 字符串上限同义。
    /// </summary>
    public const long MaxHistoryImageBytes = 30_000_000;

    /// <summary>
    /// S5 §4.2：当轮图片盘（raw 聚合，十进制）。当前 user 轮 + 本 turn 内 view_image 工具图共享，
    /// 历史不占当轮盘、当轮不占历史盘；turn 结束即弃。
    /// </summary>
    public const long MaxTurnImageBytes = 32_000_000;

    /// <summary>0/负数 → 默认 4；正数原样返回（上限由校验层拒绝，不在此钳制）。</summary>
    public static int ResolveMaxImages(int configured) =>
        configured <= 0 ? DefaultMaxImages : configured;

    /// <summary>auto|low|high 通过（大小写不敏感，显式 auto 保留），缺失/非法一律回退 high（不拒绝）。</summary>
    public static string NormalizeDetail(string? detail)
    {
        string d = (detail ?? string.Empty).Trim().ToLowerInvariant();
        return d switch
        {
            "low" => "low",
            "high" => "high",
            "auto" => "auto",
            _ => "high",
        };
    }
}
