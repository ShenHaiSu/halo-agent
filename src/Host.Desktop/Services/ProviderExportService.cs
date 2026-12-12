using System.Text;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;

namespace Host.Desktop.Services;

/// <summary>
/// 配置迁移导出编排：拉取内部配置 → 剥离密钥 → 序列化 → 交信封加密 → 落盘。
/// 不关心加密算法细节（委托 <see cref="ExportEnvelopeCodec"/>）与 UI（委托桥接层）。
/// </summary>
public sealed class ProviderExportService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ProviderConfigService _providerConfigService;
    private readonly UsageMetricsService _usageMetrics;
    private readonly StoragePathManager _storage;

    public ProviderExportService(
        ProviderConfigService providerConfigService,
        UsageMetricsService usageMetrics,
        StoragePathManager storage
    )
    {
        _providerConfigService =
            providerConfigService ?? throw new ArgumentNullException(nameof(providerConfigService));
        _usageMetrics = usageMetrics ?? throw new ArgumentNullException(nameof(usageMetrics));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
    }

    /// <summary>默认导出目录（首次导出时兜底创建）。</summary>
    public string DefaultExportDirectory => _storage.ExportsDirectory;

    /// <summary>导出到默认目录，返回落盘文件全路径。</summary>
    public Task<string> ExportAsync(string password, CancellationToken ct = default) =>
        ExportAsync(password, DefaultExportPath(), ct);

    /// <summary>导出到指定路径，返回落盘文件全路径。</summary>
    public async Task<string> ExportAsync(
        string password,
        string targetPath,
        CancellationToken ct = default
    )
    {
        ProviderExportDocument document = BuildDocument();
        string plainJson = JsonSerializer.Serialize(document, ProviderExportJsonOptions.Options);
        AssertNoSecretLeaked(plainJson);

        string envelope = await Task.Run(
                () => ExportEnvelopeCodec.Encode(plainJson, password ?? string.Empty),
                ct
            )
            .ConfigureAwait(false);

        string fullPath = string.IsNullOrWhiteSpace(targetPath)
            ? DefaultExportPath()
            : Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(fullPath, envelope, Utf8NoBom, ct).ConfigureAwait(false);
        HaloLogger.App.Info(
            $"Provider configuration exported: path={fullPath}, providers={document.Providers.Count}, usageRows={document.Usage.Count}"
        );
        return fullPath;
    }

    /// <summary>构造导出文档：复制业务字段，密钥与代理密码一律剥离。</summary>
    public ProviderExportDocument BuildDocument()
    {
        ProvidersConfigDocument source = _providerConfigService.GetProvidersConfigInternal();
        var baseUrlById = (source.Providers ?? new List<ProviderConfig>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (g.First().BaseUrl ?? string.Empty),
                StringComparer.OrdinalIgnoreCase
            );
        var document = new ProviderExportDocument
        {
            SchemaVersion = 1,
            ExportedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceMachine = Environment.MachineName,
            Providers = (source.Providers ?? new List<ProviderConfig>())
                .Where(p => p != null)
                .Select(BuildExportItem)
                .ToList(),
            Usage = _usageMetrics
                .ExportAllUsageRows()
                .Select(row =>
                {
                    // 用量行只带 ProviderId，回填源端 BaseUrl 供导入按地址重新归属（改名/换机不丢）。
                    row.ProviderBaseUrl = baseUrlById.TryGetValue(
                        row.ProviderId ?? string.Empty,
                        out string? url
                    )
                        ? url
                        : string.Empty;
                    return row;
                })
                .ToList()
        };
        return document;
    }

    private static ProviderExportItem BuildExportItem(ProviderConfig provider)
    {
        var item = new ProviderExportItem
        {
            Name = provider.Name ?? string.Empty,
            Enabled = provider.Enabled,
            BaseUrl = provider.BaseUrl ?? string.Empty,
            ProviderId = provider.Id ?? string.Empty,
            ProxyMode = provider.ProxyMode,
            CustomProxy = StripProxySecret(provider.CustomProxy),
            EnableCustomHeaders = provider.EnableCustomHeaders,
            CustomHeaders = (provider.CustomHeaders ?? new List<CustomHeaderEntry>())
                .Where(h => h != null)
                .Select(h => h.Clone())
                .ToList(),
            Models = (provider.Models ?? new List<ModelConfig>())
                .Where(m => m != null)
                .Select(m => m.Clone())
                .ToList()
        };
        return item;
    }

    /// <summary>深拷贝代理配置并清空密码三态（保留连接参数）。</summary>
    private static ManualProxyConfig? StripProxySecret(ManualProxyConfig? source)
    {
        if (source == null)
        {
            return null;
        }

        var copy = source.Clone();
        copy.Password = null;
        copy.PasswordEncrypted = null;
        copy.PasswordMasked = null;
        return copy;
    }

    /// <summary>回归护栏：序列化结果不得包含任何密钥字段名。</summary>
    private static void AssertNoSecretLeaked(string json)
    {
        string[] forbidden =
        {
            "\"apiKey\"",
            "\"apiKeyEncrypted\"",
            "\"passwordEncrypted\"",
            "\"password\"",
            "\"apiKeyMasked\"",
            "\"passwordMasked\""
        };
        foreach (string token in forbidden)
        {
            if (json.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("导出内容检测到密钥字段，已阻断导出以防止泄漏。");
            }
        }
    }

    /// <summary>默认文件名：halo-providers-{yyyyMMdd-HHmmss}.haloexport。</summary>
    public string DefaultExportPath() =>
        Path.Combine(
            DefaultExportDirectory,
            $"halo-providers-{DateTime.Now:yyyyMMdd-HHmmss}.haloexport"
        );
}
