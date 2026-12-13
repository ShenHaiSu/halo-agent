using HaloAgent.Services;
using HaloAgent.Tools;
using Host.Desktop.Mcp;

namespace Host.Desktop.Infrastructure.Adapters;

/// <summary>
/// IMcpClientBridge 宿主适配器：转发到宿主 McpClientManager.RegisterToolsInto，
/// 为子代理独立 registry 注入 mcp_discover + 已连接 server 工具（宿主 Mcp 类型不出 Host，D5）。
/// </summary>
public sealed class HostMcpClientBridgeAdapter : IMcpClientBridge
{
    private readonly McpClientManager _inner;

    public HostMcpClientBridgeAdapter(McpClientManager inner) => _inner = inner;

    public void RegisterToolsInto(ToolRegistry target) => _inner.RegisterToolsInto(target);
}
