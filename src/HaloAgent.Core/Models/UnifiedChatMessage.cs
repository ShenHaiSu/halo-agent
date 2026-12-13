using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace HaloAgent.Core.Models;

/// <summary>
/// 统一消息体（支持 user / assistant / tool / system）
/// </summary>
public sealed class UnifiedChatMessage
{
    public string Id { get; init; } = $"msg_{Guid.NewGuid():N}"[..15];
    public string Role { get; set; } = "user"; // "system" | "user" | "assistant" | "tool"
    public string? Content { get; set; }
    public string? ReasoningContent { get; set; }
    public List<UnifiedToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; } // 仅当 Role == "tool" 时有效，记录所响应的 call_id
    public string? Name { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedTokens { get; set; }

    /// <summary>P007：消息语义标记；null/'chat' = 普通消息，'compact_stub' = 压缩桩。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; }

    /// <summary>P007：桩的结构化元数据（仅 kind='compact_stub' 时非空）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MetaJson { get; set; }

    /// <summary>need09-05：本消息附带的图片引用；null/空 = 纯文本（STJ 缺字段容忍，WhenWritingNull 保证老快照零抖动）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatImageRef>? Images { get; set; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    public static UnifiedChatMessage System(string content) =>
        new() { Role = "system", Content = content };

    public static UnifiedChatMessage User(string content) =>
        new() { Role = "user", Content = content };

    public static UnifiedChatMessage Assistant(
        string? content,
        IReadOnlyList<UnifiedToolCall>? toolCalls = null,
        string? reasoningContent = null
    ) =>
        new()
        {
            Role = "assistant",
            Content = content,
            ToolCalls = toolCalls != null ? new List<UnifiedToolCall>(toolCalls) : null,
            ReasoningContent = reasoningContent
        };

    public static UnifiedChatMessage Tool(string toolCallId, string output, string? name = null) =>
        new()
        {
            Role = "tool",
            ToolCallId = toolCallId,
            Content = output,
            Name = name
        };
}
