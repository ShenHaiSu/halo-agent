using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Core.Models;

/// <summary>
/// 配置迁移文档的业务根对象（序列化后再整体加密）。
/// 结构上不承载任何密钥字段：代理密码与 API Key 在构造阶段即被剥离。
/// </summary>
public sealed class ProviderExportDocument
{
    public int SchemaVersion { get; set; } = 1;

    public string ExportedAtUtc { get; set; } = DateTime.UtcNow.ToString("O");

    public string SourceMachine { get; set; } = Environment.MachineName;

    public List<ProviderExportItem> Providers { get; set; } = new();

    public List<UsageExportRow> Usage { get; set; } = new();
}

/// <summary>
/// 单个服务商的迁移条目：别名、端点、代理（无密码）、自定义头与模型清单。
/// </summary>
public sealed class ProviderExportItem
{
    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    /// <summary>去重键：导入按此地址命中本地服务商并覆写。</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>源端 Provider Id：仅用于把用量行归属到本导出条目，导入时不落盘。</summary>
    public string ProviderId { get; set; } = string.Empty;

    public ProviderProxyMode ProxyMode { get; set; }

    public ManualProxyConfig? CustomProxy { get; set; }

    public bool EnableCustomHeaders { get; set; }

    public List<CustomHeaderEntry> CustomHeaders { get; set; } = new();

    public List<ModelConfig> Models { get; set; } = new();
}

/// <summary>
/// 用量历史的导出行。ProviderId 仅为导出快照，导入时按 BaseUrl 重新归属。
/// RequestId 是唯一键，重复导入据此去重。
/// </summary>
public sealed class UsageExportRow
{
    public string ProviderId { get; set; } = string.Empty;

    public string ProviderName { get; set; } = string.Empty;

    /// <summary>源端服务商 BaseUrl：导入按归一 BaseUrl 重新归属，改名/换机不影响。</summary>
    public string ProviderBaseUrl { get; set; } = string.Empty;

    public string ModelId { get; set; } = string.Empty;

    public string ModelDisplay { get; set; } = string.Empty;

    public string Protocol { get; set; } = string.Empty;

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CachedTokens { get; set; }

    public double HitRate { get; set; }

    public string Status { get; set; } = "ok";

    public string Source { get; set; } = "agent";

    public bool Estimated { get; set; }

    public string RequestId { get; set; } = string.Empty;

    public string SessionId { get; set; } = string.Empty;

    public string WorkspaceId { get; set; } = string.Empty;

    public string RequestDate { get; set; } = string.Empty;

    public string RequestTime { get; set; } = string.Empty;

    public string RequestDatetime { get; set; } = string.Empty;

    public string CreatedUtc { get; set; } = string.Empty;
}

/// <summary>迁移文件的信封结构：口令派生参数 + 密文，落盘为单行 Base64。</summary>
public sealed class ExportEnvelope
{
    public string Magic { get; set; } = "HALOEXPORT";

    public int Version { get; set; } = 1;

    public string Kdf { get; set; } = "PBKDF2-SHA256";

    public int Iterations { get; set; } = 100_000;

    public string Salt { get; set; } = string.Empty;

    public string Iv { get; set; } = string.Empty;

    public string Cipher { get; set; } = string.Empty;

    /// <summary>true 表示未使用用户口令，仅做混淆。</summary>
    public bool Obfuscated { get; set; }
}

/// <summary>解密后返回给前端的清单，不含任何密文与密钥。</summary>
public sealed class ImportManifest
{
    public int SchemaVersion { get; set; }

    public string ExportedAtUtc { get; set; } = string.Empty;

    public string SourceMachine { get; set; } = string.Empty;

    public int UsageRowCount { get; set; }

    public List<ImportProviderManifest> Providers { get; set; } = new();

    /// <summary>后端缓存原始文档的令牌，应用导入时凭此取回。</summary>
    public string ManifestToken { get; set; } = string.Empty;
}

public sealed class ImportProviderManifest
{
    public string TempId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public string ProxySummary { get; set; } = string.Empty;

    public bool RequiresApiKey { get; set; } = true;

    public List<ImportModelManifest> Models { get; set; } = new();
}

public sealed class ImportModelManifest
{
    public string Id { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>new=文件独有；overlap=本地已有，导入即覆盖。</summary>
    public string Relation { get; set; } = "new";

    public bool LocalEnabled { get; set; }

    public bool DefaultAction { get; set; } = true;
}

/// <summary>前端提交的导入应用请求。</summary>
public sealed class ApplyImportRequest
{
    public string ManifestToken { get; set; } = string.Empty;

    public List<ApplyProviderRequest> Providers { get; set; } = new();
}

public sealed class ApplyProviderRequest
{
    public string TempId { get; set; } = string.Empty;

    /// <summary>明文 API Key，落盘由配置服务统一加密。</summary>
    public string ApiKey { get; set; } = string.Empty;

    public List<string> ImportedModelIds { get; set; } = new();
}
