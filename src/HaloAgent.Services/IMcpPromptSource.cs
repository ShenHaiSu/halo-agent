using System.Collections.Generic;

namespace HaloAgent.Services;

/// <summary>
/// 网关侧 MCP 服务列表项视图（宿主 McpServerListItemDto 的镜像 DTO）。
/// 字段逐项对齐宿主 Host.Desktop.Mcp.McpServerListItemDto；SystemPromptBuilder 按需拼装只读取这些字段。
/// </summary>
public sealed record McpServerListItemView(
    string Id,
    string Name,
    bool Enabled,
    string Transport,
    string Status,
    int ToolCount,
    string? ErrorMessage
);

/// <summary>
/// 网关侧 MCP 工具视图（宿主 McpToolViewDto 的镜像 DTO）。
/// </summary>
public sealed record McpToolView(
    string ExternalName,
    string RemoteName,
    string Description,
    string ParametersJson = ""
);

/// <summary>
/// MCP 提示词上下文消费端接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// SystemPromptBuilder 拼装按需工具清单时只依赖本接口取「已连接服务 + 工具」，
/// 宿主 Host.Desktop.Mcp.McpClientManager 通过 HostMcpPromptSourceAdapter 实现，
/// 宿主 Mcp DTO 不出 Host。
/// </summary>
public interface IMcpPromptSource
{
    IReadOnlyList<McpServerListItemView> ListServers();

    IReadOnlyList<McpToolView> ListTools(string id);
}
