using System.Text.Json;
using System.Text.Json.Serialization;
using HaloAgent.Core.Models;

namespace Host.Desktop.Core.Models;

/// <summary>
/// 单个大模型参数配置
/// </summary>
public sealed class ModelConfig
{
    /// <summary>
    /// 模型调用标识，例如 "gpt-4o", "o3-mini", "deepseek-chat"
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// 界面展示别名（可选，为空则显示 Id）
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 协议类型：Chat ("chat") 或 Resp ("resp")
    /// </summary>
    public LlmProtocolType Protocol { get; set; } = LlmProtocolType.Chat;

    /// <summary>
    /// 最大上下文窗口 Token 数（用于上下文预算与裁剪，默认 128,000）
    /// </summary>
    public int MaxContextTokens { get; set; } = 128000;

    /// <summary>
    /// 单次回复最大输出 Token 数（用于请求体 max_tokens / max_output_tokens，默认 4,096）
    /// </summary>
    public int MaxOutputTokens { get; set; } = 4096;

    /// <summary>
    /// 默认采样温度（可选，部分推理模型可留空）
    /// </summary>
    public double? Temperature { get; set; } = 0.2;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// need09-03：是否支持视觉输入（多模态看图）。默认 false（纯文本模型）。
    /// </summary>
    public bool SupportsVision { get; set; } = false;

    /// <summary>
    /// need09-03：每轮最多发送图片数。0 = 默认 <see cref="VisionDefaults.DefaultMaxImages"/>（注意：与 need08 的 0=无限不同，图片无限会撑爆上下文）。
    /// 合法值 0..16，超限拒绝 PROVIDER_VALIDATION。
    /// </summary>
    public int MaxImagesPerTurn { get; set; } = 4;

    /// <summary>
    /// need09-03：图片清晰度透传（chat image_url.detail）。auto|low|high，缺失/非法网关回退 high（不拒绝，原图 base64 直发不压缩）。
    /// </summary>
    public string? VisionDetail { get; set; } = "high";

    /// <summary>
    /// 历史是否携带思考链：true=assistant.ReasoningContent 随上下文发出（默认开；空则省略零抖动）。
    /// </summary>
    public bool IncludeReasoningInHistory { get; set; } = true;

    /// <summary>
    /// 正文通道思维链标签的转写模式：Auto=出现标签即转入思考链（默认，无标签零抖动）；
    /// Off=关闭转写（问题提供商回退到整段正文）；On=与 Auto 同一条实现路径，仅用于显式声明该模型会写标签。
    /// </summary>
    public ThinkTagMode ThinkTagMode { get; set; } = ThinkTagMode.Auto;

    public ModelConfig Clone()
    {
        return new ModelConfig
        {
            Id = Id,
            DisplayName = DisplayName,
            Protocol = Protocol,
            MaxContextTokens = MaxContextTokens,
            MaxOutputTokens = MaxOutputTokens,
            Temperature = Temperature,
            Enabled = Enabled,
            SupportsVision = SupportsVision,
            MaxImagesPerTurn = MaxImagesPerTurn,
            VisionDetail = VisionDetail,
            IncludeReasoningInHistory = IncludeReasoningInHistory,
            ThinkTagMode = ThinkTagMode
        };
    }
}

/// <summary>
/// need09-03：服务商/模型校验失败（错误码 PROVIDER_VALIDATION）。
/// </summary>
public sealed class ProviderConfigValidationException : Exception
{
    public ProviderConfigValidationException(string field, string message)
        : base(message)
    {
        Field = field ?? string.Empty;
        Code = "PROVIDER_VALIDATION";
    }

    public string Field { get; }
    public string Code { get; }
}

/// <summary>
/// 自定义请求头条目（支持 ${session-hash} 等预设变量）
/// </summary>
public sealed class CustomHeaderEntry
{
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// 支持包含预设变量的模板字符串，如 "sess_${session-hash}"
    /// </summary>
    public string ValueTemplate { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 若勾选为敏感头，日志审计时自动掩码脱敏
    /// </summary>
    public bool IsSecret { get; set; } = false;

    public CustomHeaderEntry Clone()
    {
        return new CustomHeaderEntry
        {
            Key = Key,
            ValueTemplate = ValueTemplate,
            Enabled = Enabled,
            IsSecret = IsSecret
        };
    }
}

/// <summary>
/// 服务商下单个密钥槽：别名创建后只读，服务端强制沿用旧别名。
/// 落盘仅保留 KeyEncrypted；Key/KeyMasked/HasKey 为瞬态展示字段。
/// </summary>
public sealed class ProviderApiKeySlot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Alias { get; set; } = string.Empty;

    /// <summary>
    /// 经 DPAPI 加密后的 Base64 密文（落盘字段）。
    /// </summary>
    public string KeyEncrypted { get; set; } = string.Empty;

    /// <summary>
    /// 仅新建槽上行瞬态明文，落盘前加密并置空，绝不明文落盘。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    /// <summary>
    /// 供前端展示的脱敏掩码，下行只读。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeyMasked { get; set; }

    /// <summary>
    /// 标识该槽是否已配置有效密钥，供前端只读判断。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasKey { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ProviderApiKeySlot Clone()
    {
        return new ProviderApiKeySlot
        {
            Id = Id,
            Alias = Alias,
            KeyEncrypted = KeyEncrypted,
            Key = Key,
            KeyMasked = KeyMasked,
            HasKey = HasKey,
            CreatedAtUtc = CreatedAtUtc
        };
    }
}

/// <summary>
/// 大模型服务商配置（持久化于 config/providers.json）
/// </summary>
public sealed class ProviderConfig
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
            return Infrastructure.Storage.SecretProtector.Unprotect(ApiKeyEncrypted);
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
                    plain = Infrastructure.Storage.SecretProtector.Unprotect(slot.KeyEncrypted);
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
