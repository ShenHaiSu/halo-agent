using System.Collections.Generic;
using HaloAgent.Core.Models;

namespace HaloAgent.LlmGateway;

/// <summary>
/// LLM 网关对服务商配置的消费端视图：
/// 仅暴露网关链路真正读取的成员（基址、Id、代理模式与自定义 Header），
/// 使 LlmGatewayClient 能依赖接口而非宿主具体的 ProviderConfig（D5）。
/// 具体实现由宿主 ProviderConfig（或适配器）在 Stage 3 搬迁时提供；
/// 本接口不引入任何平台相关或宿主特定类型。
/// </summary>
public interface IProviderConfig
{
    string Id { get; }
    string Name { get; }
    string BaseUrl { get; }
    ProviderProxyMode ProxyMode { get; }
    ManualProxyConfig? CustomProxy { get; }
    bool EnableCustomHeaders { get; }
    IReadOnlyList<CustomHeaderEntry> CustomHeaders { get; }
}
