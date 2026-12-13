using System.Collections.Generic;
using System.Linq;
using HaloAgent.Services;
using Host.Desktop.Mcp;

namespace Host.Desktop.Infrastructure.Adapters;

/// <summary>
/// IMcpPromptSource 宿主适配器：转发到宿主 McpClientManager 的 ListServerDtos/ListToolDtos，
/// 并把宿主 Mcp DTO 映射为网关侧镜像 DTO（宿主 Mcp 类型不出 Host，D5）。
/// </summary>
public sealed class HostMcpPromptSourceAdapter : IMcpPromptSource
{
    private readonly McpClientManager _inner;

    public HostMcpPromptSourceAdapter(McpClientManager inner) => _inner = inner;

    public IReadOnlyList<McpServerListItemView> ListServers() =>
        _inner
            .ListServerDtos()
            .Select(s => new McpServerListItemView(
                s.Id,
                s.Name,
                s.Enabled,
                s.Transport,
                s.Status,
                s.ToolCount,
                s.ErrorMessage
            ))
            .ToList();

    public IReadOnlyList<McpToolView> ListTools(string id) =>
        _inner
            .ListToolDtos(id)
            .Select(t => new McpToolView(
                t.ExternalName,
                t.RemoteName,
                t.Description,
                t.ParametersJson
            ))
            .ToList();
}
