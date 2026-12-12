using HaloAgent.Infrastructure;

namespace HaloAgent.LlmGateway;

/// <summary>
/// LLM 网关对服务商配置的消费端视图：
/// 仅暴露网关链路真正读取的成员，使 LlmGatewayClient 能依赖接口而非宿主具体的 ProviderConfig（D5）。
/// 继承 IProxyProvider 复用代理/凭据/Header 消费面，并补充完整多槽 API Key 解析。
/// 具体实现由宿主 ProviderConfig 提供（已实现 IProviderConfig + IProxyProvider）。
/// </summary>
public interface IProviderConfig : IProxyProvider
{
    string Id { get; }
    string Name { get; }

    /// <summary>
    /// 完整多槽激活明文：激活槽优先、损坏槽顺延、无槽回退遗留单字段。
    /// 宿主 ProviderConfig.ResolveActivePlaintext() 已实现同名 public 方法，零改动满足。
    /// </summary>
    string ResolveActivePlaintext();
}
