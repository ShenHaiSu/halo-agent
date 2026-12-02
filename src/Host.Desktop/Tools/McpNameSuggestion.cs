using System.Collections.Generic;

namespace Host.Desktop.Tools;

/// <summary>
/// MCP 工具名只读建议：仅用于 UNKNOWN_TOOL 的纠错文本与 payload，不做调度路由、不改名代调。
/// Suggestion 非空表示唯一候选外名；Candidates 非空表示歧义候选（≤3）；ServerGuess 用于 mcp_discover 草稿。
/// </summary>
public sealed record McpNameSuggestion(
    string OriginalName,
    string? Suggestion,
    IReadOnlyList<string> Candidates,
    string? ServerGuess
);
