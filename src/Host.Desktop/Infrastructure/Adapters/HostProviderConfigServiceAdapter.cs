using System.Linq;
using HaloAgent.Services;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;

namespace Host.Desktop.Infrastructure.Adapters;

/// <summary>
/// IProviderConfigService 宿主适配器：转发到未迁的宿主 ProviderConfigService，
/// 并把宿主 ProviderConfig / ProvidersConfigDocument 与网关侧镜像 DTO 双向映射。
/// DPAPI 加密/解密、原子写与事件链路全部留在宿主 _inner，本适配器只做数据搬运（D5）。
/// </summary>
public sealed class HostProviderConfigServiceAdapter : IProviderConfigService
{
    private readonly ProviderConfigService _inner;

    public HostProviderConfigServiceAdapter(ProviderConfigService inner) => _inner = inner;

    /// <summary>
    /// 供宿主内部需要具体 ProviderConfigService 的装配点（如子代理工厂还原 AgentOrchestrator 构造参数）使用；
    /// 消费方仍只见 IProviderConfigService，宿主类型不出 Host（D5）。
    /// </summary>
    public ProviderConfigService Inner => _inner;

    public ProviderConfigView? GetProviderById(string providerId)
    {
        var provider = _inner.GetProviderById(providerId);
        return provider is null ? null : ToView(provider);
    }

    public ProvidersConfigDocumentView GetProvidersConfigInternal() =>
        ToView(_inner.GetProvidersConfigInternal());

    public ProvidersConfigDocumentView SaveProvidersConfig(ProvidersConfigDocumentView incoming) =>
        ToView(_inner.SaveProvidersConfig(ToHost(incoming)));

    public string GetDecryptedApiKey(ProviderConfigView provider) =>
        _inner.GetDecryptedApiKey(ToHost(provider));

    // ---- 映射：宿主类型 -> 网关侧镜像 DTO ----

    private static ProviderConfigView ToView(ProviderConfig p) =>
        new()
        {
            Id = p.Id,
            Name = p.Name,
            Enabled = p.Enabled,
            BaseUrl = p.BaseUrl,
            ApiKeyEncrypted = p.ApiKeyEncrypted,
            ApiKey = p.ApiKey,
            ApiKeyMasked = p.ApiKeyMasked,
            HasApiKey = p.HasApiKey,
            ProxyMode = p.ProxyMode,
            CustomProxy = p.CustomProxy,
            EnableCustomHeaders = p.EnableCustomHeaders,
            CustomHeaders = p.CustomHeaders,
            Models = p.Models,
            ApiKeySlots = p.ApiKeySlots,
            ActiveKeyId = p.ActiveKeyId
        };

    private static ProvidersConfigDocumentView ToView(ProvidersConfigDocument d) =>
        new()
        {
            ActiveProviderId = d.ActiveProviderId,
            ActiveModelId = d.ActiveModelId,
            Providers = d.Providers.Select(ToView).ToList()
        };

    // ---- 映射：网关侧镜像 DTO -> 宿主类型 ----

    private static ProviderConfig ToHost(ProviderConfigView v) =>
        new()
        {
            Id = v.Id,
            Name = v.Name,
            Enabled = v.Enabled,
            BaseUrl = v.BaseUrl,
            ApiKeyEncrypted = v.ApiKeyEncrypted,
            ApiKey = v.ApiKey,
            ApiKeyMasked = v.ApiKeyMasked,
            HasApiKey = v.HasApiKey,
            ProxyMode = v.ProxyMode,
            CustomProxy = v.CustomProxy,
            EnableCustomHeaders = v.EnableCustomHeaders,
            CustomHeaders = v.CustomHeaders,
            Models = v.Models,
            ApiKeySlots = v.ApiKeySlots,
            ActiveKeyId = v.ActiveKeyId
        };

    private static ProvidersConfigDocument ToHost(ProvidersConfigDocumentView v) =>
        new()
        {
            ActiveProviderId = v.ActiveProviderId,
            ActiveModelId = v.ActiveModelId,
            Providers = v.Providers.Select(ToHost).ToList()
        };
}
