using System.Collections.Generic;
using HaloAgent.Core.Models;

namespace HaloAgent.Services;

/// <summary>
/// 网关侧服务商配置视图（宿主 Host.Desktop.Core.Models.ProviderConfig 的镜像 DTO）。
/// 引入原因：宿主 ProviderConfig 定义在宿主程序集，消费方 HaloAgent.Services 禁止反向引用宿主（D5）。
/// 字段与宿主逐项对齐；宿主适配器 HostProviderConfigServiceAdapter 负责双向映射，
/// DPAPI 加密/解密仍留在宿主 ProviderConfigService 内部，本 DTO 只承载数据。
/// </summary>
public sealed class ProviderConfigView
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>DPAPI 密文 Base64（透传，不在消费方解密）。</summary>
    public string ApiKeyEncrypted { get; set; } = string.Empty;

    public string? ApiKey { get; set; }
    public string? ApiKeyMasked { get; set; }
    public bool? HasApiKey { get; set; }
    public ProviderProxyMode ProxyMode { get; set; }
    public ManualProxyConfig? CustomProxy { get; set; }
    public bool EnableCustomHeaders { get; set; }
    public List<CustomHeaderEntry> CustomHeaders { get; set; } = new();
    public List<ModelConfig> Models { get; set; } = new();
    public List<ProviderApiKeySlot> ApiKeySlots { get; set; } = new();
    public string? ActiveKeyId { get; set; }
}

/// <summary>
/// 网关侧服务商配置文档视图（宿主 ProvidersConfigDocument 的镜像 DTO）。
/// </summary>
public sealed class ProvidersConfigDocumentView
{
    public string ActiveProviderId { get; set; } = string.Empty;
    public string ActiveModelId { get; set; } = string.Empty;
    public List<ProviderConfigView> Providers { get; set; } = new();
}
