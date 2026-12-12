using HaloAgent.Core.Models;

namespace HaloAgent.Infrastructure;

/// <summary>
/// HTTP 代理设置的消费端视图：仅暴露网络组件真正读取的代理成员，
/// 使 HaloHttpClientFactory 等网络组件能依赖接口而非宿主具体的
/// ProviderConfig（D5：接口定义在消费方，实现由宿主适配器提供）。
/// </summary>
public interface IProxyProvider
{
    ProviderProxyMode ProxyMode { get; }
    ManualProxyConfig? CustomProxy { get; }
}
