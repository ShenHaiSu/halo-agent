namespace HaloAgent.Core.Models;

/// <summary>
/// 统一工具调用数据
/// </summary>
public sealed record UnifiedToolCall(
    string CallId, // 对应 Chat 的 tool_call.id 或 Responses 的 call_id
    string? ItemId, // 对应 Responses API 的 fc_xxx item id（可选）
    string FunctionName,
    string ArgumentsJson
);
