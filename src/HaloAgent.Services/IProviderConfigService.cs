namespace HaloAgent.Services;

/// <summary>
/// 服务商配置消费端接口（D5：接口定义在消费方工程 HaloAgent.Services）。
/// 加密/原子写/事件链路留守宿主 Host.Desktop.Infrastructure.Config.ProviderConfigService，
/// 宿主通过 HostProviderConfigServiceAdapter 实现本接口并把网关侧镜像 DTO 映射回宿主类型。
/// 消费方只用 ProviderConfigView / ProvidersConfigDocumentView（Core DTO + BCL），不泄漏宿主类型。
/// 方法面按 Services 族实际调用收敛：GetProviderById / GetProvidersConfigInternal / SaveProvidersConfig / GetDecryptedApiKey。
/// </summary>
public interface IProviderConfigService
{
    ProviderConfigView? GetProviderById(string providerId);

    ProvidersConfigDocumentView GetProvidersConfigInternal();

    ProvidersConfigDocumentView SaveProvidersConfig(ProvidersConfigDocumentView incoming);

    /// <summary>返回明文 API Key（解密在宿主侧完成，Services 族仅取结果）。</summary>
    string GetDecryptedApiKey(ProviderConfigView provider);
}
