using System;
using System.Collections.Generic;
using System.Linq;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;

/// <summary>
/// 网关侧服务商配置视图（宿主 Host.Desktop.Core.Models.ProviderConfig 的镜像 DTO）。
/// 字段与宿主逐项对齐；宿主适配器 HostProviderConfigServiceAdapter 负责双向映射。
/// DPAPI 解密经 Infrastructure 的 SecretProtector 完成（与宿主 ProviderConfig 同语义）。
/// 引入原因：宿主 ProviderConfig 定义在宿主程序集，消费方 HaloAgent.Services 禁止反向引用宿主（D5）。
/// </summary>
public sealed class ProviderConfigView : IProviderConfig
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

    /// <summary>IProxyProvider 显式实现（IProviderConfig 继承 IProxyProvider，共用此实现）。</summary>
    IReadOnlyList<CustomHeaderEntry> IProxyProvider.CustomHeaders => CustomHeaders;
    public List<ModelConfig> Models { get; set; } = new();
    public List<ProviderApiKeySlot> ApiKeySlots { get; set; } = new();
    public string? ActiveKeyId { get; set; }

    /// <summary>获取解密后的明文 API Key：内存明文优先，其次解密密文，无配置返回 null（与宿主侧同语义）。</summary>
    public string? GetEffectiveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            return ApiKey;
        }

        if (!string.IsNullOrWhiteSpace(ApiKeyEncrypted))
        {
            return SecretProtector.Unprotect(ApiKeyEncrypted);
        }

        return null;
    }

    /// <summary>多槽激活明文解析：激活槽优先、空槽顺延、无槽回退遗留单字段（与宿主侧同语义）。</summary>
    public string ResolveActivePlaintext()
    {
        var slots = ApiKeySlots ?? new List<ProviderApiKeySlot>();
        if (slots.Count > 0)
        {
            var ordered = new List<ProviderApiKeySlot>(slots.Count);
            var active = slots.FirstOrDefault(s =>
                s != null
                && !string.IsNullOrWhiteSpace(s.Id)
                && string.Equals(s.Id, ActiveKeyId, StringComparison.OrdinalIgnoreCase)
            );
            if (active != null)
            {
                ordered.Add(active);
            }

            foreach (var s in slots)
            {
                if (s != null && !ReferenceEquals(s, active))
                {
                    ordered.Add(s);
                }
            }

            foreach (var slot in ordered)
            {
                string plain = string.Empty;
                if (!string.IsNullOrWhiteSpace(slot.Key))
                {
                    plain = slot.Key.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(slot.KeyEncrypted))
                {
                    plain = SecretProtector.Unprotect(slot.KeyEncrypted);
                }

                if (!string.IsNullOrWhiteSpace(plain))
                {
                    return plain;
                }
            }
        }

        return GetEffectiveApiKey() ?? string.Empty;
    }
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
