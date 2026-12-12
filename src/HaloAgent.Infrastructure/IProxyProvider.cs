using System.Collections.Generic;
using HaloAgent.Core.Models;

namespace HaloAgent.Infrastructure;

/// <summary>
/// HTTP 代理与凭据设置的消费端视图：仅暴露网络组件真正读取的成员，
/// 使 HaloHttpClientFactory 等网络组件能依赖接口而非宿主具体的
/// ProviderConfig（D5：接口定义在消费方，实现由宿主适配器提供）。
/// </summary>
public interface IProxyProvider
{
    ProviderProxyMode ProxyMode { get; }
    ManualProxyConfig? CustomProxy { get; }
    string? BaseUrl { get; }

    /// <summary>解密后的明文 API Key（由实现方负责 DPAPI 解密等平台细节）。</summary>
    string? GetEffectiveApiKey();
    bool EnableCustomHeaders { get; }
    IReadOnlyList<CustomHeaderEntry> CustomHeaders { get; }
}
