using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaloAgent.Core.Models;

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

    /// <summary>经 DPAPI 加密后的 Base64 密文（落盘字段）。</summary>
    public string KeyEncrypted { get; set; } = string.Empty;

    /// <summary>仅新建槽上行瞬态明文，落盘前加密并置空，绝不明文落盘。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    /// <summary>供前端展示的脱敏掩码，下行只读。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeyMasked { get; set; }

    /// <summary>标识该槽是否已配置有效密钥，供前端只读判断。</summary>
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
