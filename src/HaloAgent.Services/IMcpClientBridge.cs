using HaloAgent.Tools;

namespace HaloAgent.Services;

/// <summary>
/// MCP 工具注册桥消费端接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// SubAgentCoordinator 为子代理独立 registry 注入 mcp_discover + 已连接 server 工具时
/// 只依赖本接口，宿主 Host.Desktop.Mcp.McpClientManager 通过 HostMcpClientBridgeAdapter 实现。
/// ToolRegistry 属已迁外部工程 HaloAgent.Tools，签名不含宿主类型。
/// </summary>
public interface IMcpClientBridge
{
    void RegisterToolsInto(ToolRegistry target);
}
