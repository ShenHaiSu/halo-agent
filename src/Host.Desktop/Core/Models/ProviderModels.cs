using System.Text.Json;
using System.Text.Json.Serialization;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.LlmGateway;

namespace Host.Desktop.Core.Models;

/// <summary>
/// 大模型服务商配置（持久化于 config/providers.json）
/// </summary>
public sealed class ProviderConfig : IProviderConfig, IProxyProvider
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "OpenAI Compatible";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 基础 URL，例如 "https://api.openai.com/v1"
    /// </summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>
    /// 经 Windows DPAPI 加密后的 Base64 密文（落盘至 providers.json）
    /// </summary>
    public string ApiKeyEncrypted { get; set; } = string.Empty;

    /// <summary>
    /// 前端编辑时传入的明文 API Key（落盘前会被 DPAPI 加密至 ApiKeyEncrypted 并置空，绝不落盘明文）
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKey { get; set; }

    /// <summary>
    /// 供前端展示的脱敏掩码（如 sk-1****9876，落盘时忽略）
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiKeyMasked { get; set; }

    /// <summary>
    /// 标识当前是否已配置有效 API Key（供前端只读判断，落盘时忽略）
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasApiKey { get; set; }

    /// <summary>
    /// 代理模式：默认 Inherit（继承全局代理配置）
    /// </summary>
    public ProviderProxyMode ProxyMode { get; set; } = ProviderProxyMode.Inherit;

    /// <summary>
    /// 当 ProxyMode == Custom 时生效的独立代理配置
    /// </summary>
    public ManualProxyConfig? CustomProxy { get; set; }

    /// <summary>
    /// 是否启用自定义请求头
    /// </summary>
    public bool EnableCustomHeaders { get; set; } = false;

    /// <summary>
    /// 自定义请求头列表
    /// </summary>
    public List<CustomHeaderEntry> CustomHeaders { get; set; } = new();

    /// <summary>IProviderConfig 显式实现。</summary>
    IReadOnlyList<CustomHeaderEntry> IProviderConfig.CustomHeaders => CustomHeaders;

    /// <summary>IProxyProvider 显式实现。</summary>
    IReadOnlyList<CustomHeaderEntry> IProxyProvider.CustomHeaders => CustomHeaders;

    /// <summary>
    /// 该 Provider 下的可用模型列表
    /// </summary>
    public List<ModelConfig> Models { get; set; } = new();

    /// <summary>
    /// 多密钥槽列表：有槽时按激活指针解析，无槽回退遗留单字段。
    /// </summary>
    public List<ProviderApiKeySlot> ApiKeySlots { get; set; } = new();

    /// <summary>
    /// 当前激活密钥槽 Id；非法或缺失时回退首槽。
    /// </summary>
    public string? ActiveKeyId { get; set; }

    public ProviderConfig Clone()
    {
        return new ProviderConfig
        {
            Id = Id,
            Name = Name,
            Enabled = Enabled,
            BaseUrl = BaseUrl,
            ApiKeyEncrypted = ApiKeyEncrypted,
            ApiKey = ApiKey,
            ApiKeyMasked = ApiKeyMasked,
            HasApiKey = HasApiKey,
            ApiKeySlots = ApiKeySlots.Select(s => s.Clone()).ToList(),
            ActiveKeyId = ActiveKeyId,
            ProxyMode = ProxyMode,
            CustomProxy = CustomProxy?.Clone(),
            EnableCustomHeaders = EnableCustomHeaders,
            CustomHeaders = CustomHeaders.Select(h => h.Clone()).ToList(),
            Models = Models.Select(m => m.Clone()).ToList()
        };
    }

    /// <summary>
    /// 获取解密后的明文 API Key（优先读取内存中的 ApiKey，若为空则通过 DPAPI 解密 ApiKeyEncrypted）
    /// </summary>
    public string GetEffectiveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            return ApiKey;
        }

        if (!string.IsNullOrWhiteSpace(ApiKeyEncrypted))
        {
            return SecretProtector.Unprotect(ApiKeyEncrypted);
        }

        return string.Empty;
    }

    /// <summary>
    /// 激活槽统一解析：有槽读激活槽、无槽回退遗留；损坏槽顺延下一槽。
    /// </summary>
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

        return GetEffectiveApiKey();
    }
}

/// <summary>
/// providers.json 根文档结构
/// </summary>
public sealed class ProvidersConfigDocument
{
    public string ActiveProviderId { get; set; } = string.Empty;

    public string ActiveModelId { get; set; } = string.Empty;

    public List<ProviderConfig> Providers { get; set; } = new();
}
