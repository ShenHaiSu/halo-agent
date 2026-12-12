using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Logging;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Network;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.ModelCatalog.ModelsDev;

namespace Host.Desktop.ModelCatalog;

/// <summary>
/// 供应商模型拉取编排：取服务商 → 解密密钥 → 组 GET /models 请求 → 经代理中枢发送 → 解析 → 差分 → 辅路富化。
/// 只读快照，不落盘；密钥与秘密头永不记日志。
/// 辅路（models.dev）为 best-effort：失败只记 Warn 且 EnrichedCount=0，主路失败语义、错误码、三态差分全部不变。
/// </summary>
public sealed class ProviderModelCatalogService
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    private readonly ProviderConfigService _providerConfigService;
    private readonly HaloHttpClientFactory _httpClientFactory;
    private readonly ModelCatalogIgnoreStore _ignoreStore;
    private readonly ModelsDevCache? _modelsDevCache;

    public ProviderModelCatalogService(
        ProviderConfigService providerConfigService,
        HaloHttpClientFactory httpClientFactory,
        ModelCatalogIgnoreStore ignoreStore,
        ModelsDevCache? modelsDevCache = null
    )
    {
        _providerConfigService =
            providerConfigService ?? throw new ArgumentNullException(nameof(providerConfigService));
        _httpClientFactory =
            httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _ignoreStore = ignoreStore ?? throw new ArgumentNullException(nameof(ignoreStore));
        _modelsDevCache = modelsDevCache;
    }

    public async Task<FetchProviderModelsResult> FetchAsync(
        string? providerId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.RequestInvalid,
                "服务商 Id 不能为空"
            );
        }

        ProviderConfig? provider = _providerConfigService.GetProviderById(providerId.Trim());
        if (provider == null)
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.ProviderNotFound,
                "服务商不存在，请刷新后重试"
            );
        }

        string modelsUrl = HeaderVariableResolver.ResolveModelsEndpointUrl(provider.BaseUrl);
        string apiKey = _providerConfigService.GetDecryptedApiKey(provider);
        bool missingKey = string.IsNullOrWhiteSpace(apiKey);
        string proxySummary = _httpClientFactory.ResolveEffectiveProxy(provider).ToDisplaySummary();

        var sw = Stopwatch.StartNew();
        string body;
        try
        {
            body = await DownloadModelsAsync(provider, modelsUrl, apiKey, ct).ConfigureAwait(false);
        }
        catch (ProviderModelCatalogException)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            HaloLogger.App.Warn($"[ModelCatalog] provider={provider.Name} 拉取超时或取消：{ex.Message}");
            throw new ProviderModelCatalogException(CatalogErrorCodes.Timeout, "连接超时，请检查代理与网络");
        }
        catch (HttpRequestException ex)
        {
            HaloLogger.App.Warn($"[ModelCatalog] provider={provider.Name} 网络失败：{ex.Message}");
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.NetworkError,
                $"连接失败：{ex.Message}"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"[ModelCatalog] provider={provider.Name} 拉取异常：{ex.Message}");
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.NetworkError,
                $"连接失败：{ex.Message}"
            );
        }
        finally
        {
            sw.Stop();
        }

        var discovered = ProviderModelsParser.Parse(body, out _).ToList();
        if (discovered.Count == 0 && IsUnparsable(body))
        {
            HaloLogger.App.Warn($"[ModelCatalog] provider={provider.Name} 返回不可解析，已截断记录");
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.ParseError,
                "供应商返回不可解析，已记录日志"
            );
        }

        HashSet<string> ignored = _ignoreStore.Load(provider.Id);
        ProviderModelDiffCalculator.ApplyDiff(discovered, provider.Models, ignored);

        HaloLogger.App.Info(
            $"[ModelCatalog] provider={provider.Name} count={discovered.Count} elapsed={sw.ElapsedMilliseconds}ms proxy={proxySummary}"
        );

        var result = new FetchProviderModelsResult
        {
            ProviderId = provider.Id,
            ModelsUrl = modelsUrl,
            EffectiveProxySummary = proxySummary,
            ElapsedMs = sw.ElapsedMilliseconds,
            Models = discovered
        };

        await EnrichBestEffortAsync(discovered, provider, result, ct).ConfigureAwait(false);

        return result;
    }

    private async Task<string> DownloadModelsAsync(
        ProviderConfig provider,
        string modelsUrl,
        string apiKey,
        CancellationToken ct
    )
    {
        using var client = _httpClientFactory.CreateClient(provider);
        using var request = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
        request.Headers.UserAgent.ParseAdd("HaloAgent/1.0 (Win7-Win11; CefSharp109)");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        var headerCtx = HeaderVariableResolver.CreateContext(
            workspacePath: Environment.CurrentDirectory,
            sessionId: "probe-model-catalog",
            providerId: provider.Id,
            providerName: provider.Name,
            modelId: provider.Models.FirstOrDefault()?.Id ?? "probe-model"
        );
        HeaderVariableResolver.ApplyCustomHeaders(request, provider, headerCtx);

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        int statusCode = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.Unauthorized || (int)response.StatusCode == 403)
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.UpstreamAuth,
                $"鉴权失败：检查 Key 与自定义头（Models 端点：{modelsUrl}）"
            );
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.UpstreamNotFound,
                $"供应商无此路径：检查 BaseUrl（Models 端点：{modelsUrl}）"
            );
        }

        if (statusCode >= 500)
        {
            HaloLogger.App.Warn($"[ModelCatalog] provider={provider.Name} 上游异常 HTTP {statusCode}");
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.UpstreamError,
                $"上游异常 HTTP {statusCode}，稍后重试"
            );
        }

        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        char[] buffer = new char[8192];
        var builder = new System.Text.StringBuilder();
        int totalBytes = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            totalBytes += System.Text.Encoding.UTF8.GetByteCount(buffer, 0, read);
            if (totalBytes > MaxBodyBytes)
            {
                throw new ProviderModelCatalogException(
                    CatalogErrorCodes.ParseError,
                    "供应商返回超限，已记录日志"
                );
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    /// <summary>
    /// 辅路富化（best-effort）：ApplyDiff 之后执行；开关关闭/缓存缺失/任何异常一律降级为无富化，
    /// 主路结果原样返回且 EnrichedCount=0。
    /// </summary>
    private async Task EnrichBestEffortAsync(
        List<DiscoveredProviderModel> discovered,
        ProviderConfig provider,
        FetchProviderModelsResult result,
        CancellationToken ct
    )
    {
        var sw2 = Stopwatch.StartNew();
        try
        {
            if (!ModelsDevCache.IsEnabled())
            {
                return;
            }

            ModelsDevCache? cache = _modelsDevCache;
            if (cache == null)
            {
                return;
            }

            ModelsDevCache.SnapshotResult snap = await cache
                .GetSnapshotAsync(provider, ct)
                .ConfigureAwait(false);
            ModelsDevMapper.Enrich(discovered, provider, snap.Snapshot);
            result.ModelsDevStale = snap.Stale;
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn("[ModelCatalog][models.dev] enrich skipped: " + ex.Message);
        }
        finally
        {
            sw2.Stop();
            result.EnrichElapsedMs = sw2.ElapsedMilliseconds;
            try
            {
                result.EnrichedCount = discovered.Count(m =>
                    ModelsDevMapper.IsAutoApplicable(m.MatchConfidence)
                );
            }
            catch
            {
                result.EnrichedCount = 0;
            }
        }
    }

    private static bool IsUnparsable(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        string trimmed = body.TrimStart();
        return !trimmed.StartsWith("{", StringComparison.Ordinal)
            && !trimmed.StartsWith("[", StringComparison.Ordinal);
    }

    public ProvidersConfigDocument Import(ImportDiscoveredModelsRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ProviderId))
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.RequestInvalid,
                "服务商 Id 不能为空"
            );
        }

        var distinctIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in request.ModelIds ?? new List<string>())
        {
            string id = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
            {
                continue;
            }

            distinctIds.Add(id);
        }

        if (distinctIds.Count == 0)
        {
            throw new ProviderModelCatalogException(CatalogErrorCodes.RequestInvalid, "请选择至少一个模型");
        }

        ProviderConfig? provider = _providerConfigService.GetProviderById(
            request.ProviderId.Trim()
        );
        if (provider == null)
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.ProviderNotFound,
                "服务商不存在，请刷新后重试"
            );
        }

        foreach (string id in distinctIds)
        {
            ModelConfig? existing = provider.Models.FirstOrDefault(m =>
                string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (existing != null)
            {
                if (!existing.Enabled)
                {
                    existing.Enabled = true;
                }

                continue;
            }

            // P3：新模型默认值与新建模型行同源（旧魔法数），仅当字段仍等于旧魔法数时才填入建议值；
            // 用户改过的值（与魔法数不同）一律保留。Protocol/MaxImagesPerTurn/VisionDetail 永远不动。
            var created = new ModelConfig
            {
                Id = id,
                DisplayName = id,
                Protocol = LlmProtocolType.Chat,
                MaxContextTokens = 128000,
                MaxOutputTokens = 4096,
                Temperature = 0.2,
                Enabled = true,
                SupportsVision = false,
                MaxImagesPerTurn = 4,
                VisionDetail = "high",
                IncludeReasoningInHistory = true,
                ThinkTagMode = ThinkTagMode.Auto
            };
            ModelsDevSuggestion? suggestion = null;
            if (request.Suggestions != null)
            {
                if (!request.Suggestions.TryGetValue(id, out suggestion))
                {
                    foreach (var kv in request.Suggestions)
                    {
                        if (string.Equals(kv.Key?.Trim(), id, StringComparison.OrdinalIgnoreCase))
                        {
                            suggestion = kv.Value;
                            break;
                        }
                    }
                }
            }

            ApplySuggestionOrDefault(created, suggestion);
            provider.Models.Add(created);
        }

        HashSet<string> ignored = _ignoreStore.Load(provider.Id);
        foreach (string id in distinctIds)
        {
            ignored.Remove(id);
        }

        _ignoreStore.Save(provider.Id, ignored);
        return _providerConfigService.UpsertProvider(provider);
    }

    /// <summary>
    /// P3 建议值填入（手动值神圣不可侵犯）：仅当字段仍等于旧魔法数时才填入；
    /// 置信度仅 exact/suffix 自动填；脏清洗与 Mapper 同源；Protocol/MaxImagesPerTurn/VisionDetail 永不动。
    /// </summary>
    internal static void ApplySuggestionOrDefault(
        ModelConfig created,
        ModelsDevSuggestion? suggestion
    )
    {
        if (created == null)
        {
            return;
        }

        if (suggestion == null || !ModelsDevMapper.IsAutoApplicable(suggestion.MatchConfidence))
        {
            return;
        }

        if (
            created.MaxContextTokens == 128000
            && suggestion.SuggestedContextTokens is int ctx
            && ctx > 0
        )
        {
            created.MaxContextTokens =
                ctx > ModelsDevMapper.ContextClampMax ? ModelsDevMapper.ContextClampMax : ctx;
        }

        if (
            created.MaxOutputTokens == 4096
            && suggestion.SuggestedOutputTokens is int output
            && output > 0
        )
        {
            created.MaxOutputTokens =
                output > ModelsDevMapper.OutputClampMax ? ModelsDevMapper.OutputClampMax : output;
        }

        if (!created.SupportsVision && suggestion.SuggestedVision == true)
        {
            created.SupportsVision = true;
        }

        if (created.Temperature == 0.2 && suggestion.SuggestedTemperatureNull == true)
        {
            created.Temperature = null;
        }

        string hint = (suggestion.DisplayNameHint ?? string.Empty).Trim();
        string curName = (created.DisplayName ?? string.Empty).Trim();
        string curId = (created.Id ?? string.Empty).Trim();
        if (
            !string.IsNullOrEmpty(hint)
            && (
                string.IsNullOrEmpty(curName)
                || string.Equals(curName, curId, StringComparison.Ordinal)
            )
        )
        {
            created.DisplayName = hint;
        }
    }

    public HashSet<string> SetIgnored(
        string? providerId,
        IEnumerable<string>? modelIds,
        bool ignored
    )
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.RequestInvalid,
                "服务商 Id 不能为空"
            );
        }

        ProviderConfig? provider = _providerConfigService.GetProviderById(providerId.Trim());
        if (provider == null)
        {
            throw new ProviderModelCatalogException(
                CatalogErrorCodes.ProviderNotFound,
                "服务商不存在，请刷新后重试"
            );
        }

        var set = _ignoreStore.Load(provider.Id);
        if (modelIds != null)
        {
            foreach (string? raw in modelIds)
            {
                string id = (raw ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                if (ignored)
                {
                    set.Add(id);
                }
                else
                {
                    set.Remove(id);
                }
            }
        }

        _ignoreStore.Save(provider.Id, set);
        return set;
    }
}

/// <summary>
/// 供应商模型目录业务异常：携带前端只判码的错误码。
/// </summary>
public sealed class ProviderModelCatalogException : Exception
{
    public ProviderModelCatalogException(string code, string message)
        : base(message)
    {
        Code = code ?? CatalogErrorCodes.RequestInvalid;
    }

    public string Code { get; }
}
