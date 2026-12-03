using System.Collections.Concurrent;
using System.Text.Json;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Services;

/// <summary>
/// 配置迁移导入编排：解密生成清单（带令牌缓存）→ 按 baseUrl 去重复写 → 用量按 baseUrl 重映射合并。
/// 落盘统一走 <see cref="ProviderConfigService.SaveProvidersConfig"/>，不旁路加密/原子写/事件链路。
/// </summary>
public sealed class ProviderImportService
{
    public const string CodeTokenExpired = "IMPORT_TOKEN_EXPIRED";

    private static readonly TimeSpan ManifestTtl = TimeSpan.FromMinutes(10);

    private readonly ProviderConfigService _providerConfigService;
    private readonly UsageMetricsService _usageMetrics;
    private readonly ConcurrentDictionary<string, ManifestCacheEntry> _manifestCache = new();

    public ProviderImportService(
        ProviderConfigService providerConfigService,
        UsageMetricsService usageMetrics
    )
    {
        _providerConfigService =
            providerConfigService ?? throw new ArgumentNullException(nameof(providerConfigService));
        _usageMetrics = usageMetrics ?? throw new ArgumentNullException(nameof(usageMetrics));
    }

    /// <summary>读取文件并解密，生成导入清单；清单与原始文档按令牌缓存 10 分钟。</summary>
    public async Task<ImportManifest> DecodeAsync(
        string filePath,
        string password,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new ImportManifestException(ExportEnvelopeCodec.CodeEnvelopeInvalid, "导出文件不存在。");
        }

        string content = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
        string plainJson = ExportEnvelopeCodec.Decode(content, password ?? string.Empty);
        var document = JsonSerializer.Deserialize<ProviderExportDocument>(
            plainJson,
            ProviderExportJsonOptions.Options
        );
        if (document == null)
        {
            throw new ImportManifestException(
                ExportEnvelopeCodec.CodeEnvelopeInvalid,
                "导出文件内容无法解析。"
            );
        }

        if (document.SchemaVersion > 1)
        {
            throw new ImportManifestException(
                ExportEnvelopeCodec.CodeSchemaUnsupported,
                $"导出文件结构版本 {document.SchemaVersion} 高于当前支持范围。"
            );
        }

        ProvidersConfigDocument local = _providerConfigService.GetProvidersConfigInternal();
        var manifest = BuildManifest(document, local);
        string token = Guid.NewGuid().ToString("N");
        manifest.ManifestToken = token;

        PruneExpired();
        _manifestCache[token] = new ManifestCacheEntry(
            manifest,
            document,
            DateTime.UtcNow.Add(ManifestTtl)
        );
        return manifest;
    }

    /// <summary>按令牌取回文档并应用导入，返回落盘后的最新配置文档。</summary>
    public ProvidersConfigDocument ApplyAsync(
        ApplyImportRequest request,
        CancellationToken ct = default
    )
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ManifestToken))
        {
            throw new ImportManifestException(CodeTokenExpired, "清单已过期，请重新解密。");
        }

        if (
            !_manifestCache.TryGetValue(request.ManifestToken, out var entry)
            || entry.Expiry < DateTime.UtcNow
        )
        {
            _manifestCache.TryRemove(request.ManifestToken, out _);
            throw new ImportManifestException(CodeTokenExpired, "清单已过期，请重新解密。");
        }

        ProviderExportDocument document = entry.Document;
        ProvidersConfigDocument local = _providerConfigService.GetProvidersConfigInternal();
        var localByBaseUrl = BuildLocalIndex(local);

        var requestByTempId = (request.Providers ?? new List<ApplyProviderRequest>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.TempId))
            .GroupBy(p => p.TempId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var merged = new List<ProviderConfig>();
        var usageTargets = new Dictionary<string, UsageMergeTarget>(
            StringComparer.OrdinalIgnoreCase
        );
        int appliedCount = 0;

        foreach (ProviderExportItem item in document.Providers ?? new List<ProviderExportItem>())
        {
            string baseUrl = (item.BaseUrl ?? string.Empty).Trim();
            localByBaseUrl.TryGetValue(baseUrl, out ProviderConfig? localProvider);
            bool hasRequest = TryFindRequestByBaseUrl(
                requestByTempId,
                entry.Manifest,
                baseUrl,
                out ApplyProviderRequest? apply
            );

            if (!hasRequest)
            {
                // 用户未在向导中提交该 Provider：保留本地原状（未命中则跳过）。
                if (localProvider != null)
                {
                    merged.Add(localProvider);
                }

                continue;
            }

            appliedCount++;
            ProviderConfig target = BuildTargetProvider(item, localProvider, apply!);
            merged.Add(target);
            // 用量行只带服务商名（导出条目无 Id），按名称建立重映射。
            usageTargets[item.Name ?? string.Empty] = new UsageMergeTarget(target.Id, target.Name);
        }

        // 保留本地未被导入的 Provider（按 Id 去重，避免重复添加）。
        var mergedIds = merged
            .Select(p => p.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (ProviderConfig localProvider in local.Providers ?? new List<ProviderConfig>())
        {
            if (localProvider != null && !mergedIds.Contains(localProvider.Id))
            {
                merged.Add(localProvider);
            }
        }

        var documentToSave = new ProvidersConfigDocument
        {
            ActiveProviderId = local.ActiveProviderId ?? string.Empty,
            ActiveModelId = local.ActiveModelId ?? string.Empty,
            Providers = merged
        };

        ProvidersConfigDocument saved = _providerConfigService.SaveProvidersConfig(documentToSave);

        int inserted = _usageMetrics.MergeUsage(
            document.Usage ?? new List<UsageExportRow>(),
            usageTargets
        );

        _manifestCache.TryRemove(request.ManifestToken, out _);
        HaloLogger.App.Info(
            $"Provider configuration imported: applied={appliedCount}, usageInserted={inserted}, providers={saved.Providers.Count}"
        );
        return saved;
    }

    private static bool TryFindRequestByBaseUrl(
        IReadOnlyDictionary<string, ApplyProviderRequest> requestByTempId,
        ImportManifest manifest,
        string baseUrl,
        out ApplyProviderRequest? apply
    )
    {
        apply = null;
        var manifestProvider = (
            manifest.Providers ?? new List<ImportProviderManifest>()
        ).FirstOrDefault(p =>
            string.Equals(
                (p.BaseUrl ?? string.Empty).Trim(),
                baseUrl,
                StringComparison.OrdinalIgnoreCase
            )
        );
        if (manifestProvider == null)
        {
            return false;
        }

        return requestByTempId.TryGetValue(manifestProvider.TempId, out apply) && apply != null;
    }

    private static ProviderConfig BuildTargetProvider(
        ProviderExportItem item,
        ProviderConfig? localProvider,
        ApplyProviderRequest apply
    )
    {
        var target = new ProviderConfig
        {
            Id = string.IsNullOrWhiteSpace(localProvider?.Id)
                ? Guid.NewGuid().ToString("N")
                : localProvider!.Id,
            Name = item.Name ?? string.Empty,
            Enabled = item.Enabled,
            BaseUrl = item.BaseUrl ?? string.Empty,
            ProxyMode = item.ProxyMode,
            CustomProxy = BuildProxy(item.CustomProxy, localProvider?.CustomProxy),
            EnableCustomHeaders = item.EnableCustomHeaders,
            CustomHeaders = (item.CustomHeaders ?? new List<CustomHeaderEntry>())
                .Select(h => h.Clone())
                .ToList(),
            Models = FilterModels(item.Models, apply.ImportedModelIds),
            ApiKey = string.IsNullOrWhiteSpace(apply.ApiKey) ? null : apply.ApiKey.Trim()
        };

        if (string.IsNullOrWhiteSpace(target.ApiKey) && localProvider != null)
        {
            // 用户未填 key 时沿用本地已加密密文，避免把已有密钥清空。
            target.ApiKeyEncrypted = localProvider.ApiKeyEncrypted;
            target.ApiKeySlots = localProvider.ApiKeySlots.Select(s => s.Clone()).ToList();
            target.ActiveKeyId = localProvider.ActiveKeyId;
        }
        else if (!string.IsNullOrWhiteSpace(target.ApiKey))
        {
            // 首版语义：导入单 key 落首槽并激活；二期再扩展多 key 迁移。
            var importedSlot = new ProviderApiKeySlot
            {
                Id = Guid.NewGuid().ToString("N"),
                Alias = "default",
                Key = target.ApiKey.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            };
            target.ApiKeySlots = new List<ProviderApiKeySlot> { importedSlot };
            target.ActiveKeyId = importedSlot.Id;
            target.ApiKey = null;
        }

        return target;
    }

    /// <summary>导出文件不含代理密码：命中本地时沿用本地密文，新 Provider 留空。</summary>
    private static ManualProxyConfig? BuildProxy(
        ManualProxyConfig? exported,
        ManualProxyConfig? localProxy
    )
    {
        if (exported == null)
        {
            return null;
        }

        var proxy = exported.Clone();
        proxy.Password = null;
        proxy.PasswordMasked = null;
        proxy.PasswordEncrypted = localProxy?.PasswordEncrypted ?? string.Empty;
        return proxy;
    }

    private static List<ModelConfig> FilterModels(
        List<ModelConfig>? models,
        List<string>? importedModelIds
    )
    {
        var keep = (importedModelIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return (models ?? new List<ModelConfig>())
            .Where(m => m != null && keep.Contains(m.Id ?? string.Empty))
            .Select(m => m.Clone())
            .ToList();
    }

    private static Dictionary<string, ProviderConfig> BuildLocalIndex(ProvidersConfigDocument local)
    {
        return (local.Providers ?? new List<ProviderConfig>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.BaseUrl))
            .GroupBy(p => p.BaseUrl.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    private static ImportManifest BuildManifest(
        ProviderExportDocument document,
        ProvidersConfigDocument local
    )
    {
        var localByBaseUrl = BuildLocalIndex(local);
        var manifest = new ImportManifest
        {
            SchemaVersion = document.SchemaVersion,
            ExportedAtUtc = document.ExportedAtUtc ?? string.Empty,
            SourceMachine = document.SourceMachine ?? string.Empty,
            UsageRowCount = document.Usage?.Count ?? 0
        };

        foreach (ProviderExportItem item in document.Providers ?? new List<ProviderExportItem>())
        {
            string baseUrl = (item.BaseUrl ?? string.Empty).Trim();
            localByBaseUrl.TryGetValue(baseUrl, out ProviderConfig? localProvider);
            var localModelIds =
                localProvider
                    ?.Models.Where(m => !string.IsNullOrWhiteSpace(m.Id))
                    .Select(m => m.Id.Trim().ToLowerInvariant())
                    .ToHashSet() ?? new HashSet<string>();

            var models = (item.Models ?? new List<ModelConfig>())
                .Where(m => m != null && !string.IsNullOrWhiteSpace(m.Id))
                .Select(m =>
                {
                    bool overlap = localModelIds.Contains(m.Id.Trim().ToLowerInvariant());
                    return new ImportModelManifest
                    {
                        Id = m.Id,
                        DisplayName = string.IsNullOrWhiteSpace(m.DisplayName)
                            ? m.Id
                            : m.DisplayName,
                        Relation = overlap ? "overlap" : "new",
                        LocalEnabled =
                            overlap
                            && (
                                localProvider
                                    ?.Models.FirstOrDefault(x =>
                                        string.Equals(
                                            x.Id,
                                            m.Id,
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                    )
                                    ?.Enabled ?? false
                            ),
                        DefaultAction = true
                    };
                })
                .ToList();

            manifest.Providers.Add(
                new ImportProviderManifest
                {
                    TempId = Guid.NewGuid().ToString("N"),
                    Name = item.Name ?? string.Empty,
                    BaseUrl = item.BaseUrl ?? string.Empty,
                    Enabled = item.Enabled,
                    ProxySummary = DescribeProxy(item),
                    RequiresApiKey = true,
                    Models = models
                }
            );
        }

        return manifest;
    }

    /// <summary>展示用代理摘要（不含任何密码）。</summary>
    private static string DescribeProxy(ProviderExportItem item)
    {
        if (item.ProxyMode == ProviderProxyMode.None)
        {
            return "DIRECT (No Proxy)";
        }

        if (item.ProxyMode == ProviderProxyMode.Custom && item.CustomProxy != null)
        {
            string scheme = string.IsNullOrWhiteSpace(item.CustomProxy.Scheme)
                ? "http"
                : item.CustomProxy.Scheme;
            return $"CUSTOM ({scheme}://{item.CustomProxy.Host}:{item.CustomProxy.Port})";
        }

        return "INHERIT (继承全局代理)";
    }

    private void PruneExpired()
    {
        DateTime now = DateTime.UtcNow;
        foreach (var pair in _manifestCache)
        {
            if (pair.Value.Expiry < now)
            {
                _manifestCache.TryRemove(pair.Key, out _);
            }
        }
    }

    private sealed record ManifestCacheEntry(
        ImportManifest Manifest,
        ProviderExportDocument Document,
        DateTime Expiry
    );
}

/// <summary>清单生成/应用阶段的失败，<see cref="Code"/> 为稳定错误码。</summary>
public sealed class ImportManifestException : Exception
{
    public ImportManifestException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
