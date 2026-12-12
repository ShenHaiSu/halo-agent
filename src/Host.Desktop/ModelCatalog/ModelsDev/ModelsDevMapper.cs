using System.Text.Json;
using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;

namespace Host.Desktop.ModelCatalog.ModelsDev;

/// <summary>
/// models.dev 富化映射器（纯函数，可单测）：归一化索引 + 三级回退 + 脏清洗。
/// 归一化与 P0 脚本同源：trim → toLower → 取最后一段 '/' → 去渠道前缀 (pro/、~) → 去空格。
/// 回退：BaseUrl host == api host → Name 模糊 → 全库按模型 id 反查 + canonical_model_id 归一（官方 lab 优先）。
/// 置信度：exact（归一后 raw 全等）/ suffix（归一相等但 raw 不等）/ canonical（经 canonical 归一）/ family（仅 family 名相等）/ none。
/// 脏清洗：context==0→null；context&gt;10M→钳制；output&gt;256000→钳制并保留源值供 badge；
/// temperature:false→SuggestedTemperatureNull=true；modalities.input∋image→SuggestedVision=true。
/// </summary>
public static class ModelsDevMapper
{
    /// <summary>context 脏数据：0 表示按张计价（图片/TTS），直接丢弃。</summary>
    public const int ContextDirtyZero = 0;

    /// <summary>context 上限：超过钳制并标 family 提示。</summary>
    public const int ContextClampMax = 10_000_000;

    /// <summary>output 上限：前端输入框 max=256000，超限钳制。</summary>
    public const int OutputClampMax = 256000;

    /// <summary>可自动填入的置信度档（与 EnrichedCount 口径一致）。</summary>
    public static bool IsAutoApplicable(string? confidence) =>
        string.Equals(confidence, "exact", StringComparison.Ordinal)
        || string.Equals(confidence, "suffix", StringComparison.Ordinal);

    public static string NormalizeModelId(string? raw)
    {
        string s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        int slash = s.LastIndexOf('/');
        if (slash >= 0)
        {
            s = s[(slash + 1)..];
        }

        s = s.Trim();
        while (true)
        {
            if (s.StartsWith("pro/", StringComparison.Ordinal))
            {
                s = s["pro/".Length..];
                continue;
            }

            if (s.StartsWith("~", StringComparison.Ordinal))
            {
                s = s[1..];
                continue;
            }

            break;
        }

        if (s.Length == 0)
        {
            return string.Empty;
        }

        // 去空格（含全角/制表符等空白）。
        var builder = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    public static string HostOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        try
        {
            var uri = new Uri(url.Trim(), UriKind.Absolute);
            return (uri.Host ?? string.Empty).Trim().ToLowerInvariant().TrimEnd('.');
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>对 discovered 列表就地富化（best-effort：逐条 try/catch，单条失败不影响其余）。</summary>
    public static void Enrich(
        IList<DiscoveredProviderModel>? discovered,
        ProviderConfig? provider,
        ModelsDevSnapshot? snapshot
    )
    {
        if (discovered == null || discovered.Count == 0 || snapshot == null || snapshot.IsEmpty)
        {
            return;
        }

        foreach (DiscoveredProviderModel item in discovered)
        {
            try
            {
                EnrichOne(item, provider, snapshot);
            }
            catch
            {
                // 单条富化失败保持裸 id，不上浮。
            }
        }
    }

    private static void EnrichOne(
        DiscoveredProviderModel item,
        ProviderConfig? provider,
        ModelsDevSnapshot snapshot
    )
    {
        string raw = (item.Id ?? string.Empty).Trim();
        string norm = NormalizeModelId(raw);
        if (string.IsNullOrEmpty(norm))
        {
            return;
        }

        string rawLower = raw.ToLowerInvariant();
        string? localBaseUrl = provider?.BaseUrl;
        string? localName = provider?.Name;
        string? localProviderId = provider?.Id;

        // L1：BaseUrl host == api host。
        List<ModelsDevCandidate>? scoped = null;
        string? localHost = HostOf(localBaseUrl);
        if (!string.IsNullOrEmpty(localHost))
        {
            scoped = snapshot.FindByNormAndApiHost(norm, localHost);
            if (scoped.Count > 0)
            {
                ApplyCandidate(item, rawLower, scoped, snapshot);
                return;
            }
        }

        // L2：Name 模糊（任一方向包含，或共享长度>=4 的 token）。
        if (!string.IsNullOrWhiteSpace(localName) || !string.IsNullOrWhiteSpace(localProviderId))
        {
            scoped = snapshot.FindByNormAndNameFuzzy(norm, localProviderId, localName, localName);
            if (scoped.Count > 0)
            {
                ApplyCandidate(item, rawLower, scoped, snapshot);
                return;
            }
        }

        // L3a：全库按模型 id 反查。
        scoped = snapshot.FindByNorm(norm);
        if (scoped.Count > 0)
        {
            ApplyCandidate(item, rawLower, scoped, snapshot);
            return;
        }

        // L3b：canonical_model_id 归一。
        scoped = snapshot.FindByCanonicalNorm(norm);
        if (scoped.Count > 0)
        {
            ModelsDevCandidate rep = PickRepresentative(scoped);
            ApplyRepresentative(item, rep, "canonical");
            return;
        }

        // L3c：family 档（仅提示，不自动覆盖）。
        if (snapshot.Families.Contains(norm))
        {
            item.MatchConfidence = "family";
            item.MatchSource = null;
            return;
        }

        item.MatchConfidence = "none";
        item.MatchSource = null;
    }

    private static void ApplyCandidate(
        DiscoveredProviderModel item,
        string rawLower,
        List<ModelsDevCandidate> scoped,
        ModelsDevSnapshot snapshot
    )
    {
        ModelsDevCandidate rep = PickRepresentative(scoped);
        string tier = TierOf(scoped, rawLower);
        // L3 全库反查命中但 raw 全等即 exact；L1/L2 同理按 raw 全等判定。
        ApplyRepresentative(item, rep, tier);
    }

    private static string TierOf(List<ModelsDevCandidate> cands, string rawLower)
    {
        foreach (ModelsDevCandidate c in cands)
        {
            string mid = (c.ModelId ?? string.Empty).Trim().ToLowerInvariant();
            if (string.Equals(mid, rawLower, StringComparison.Ordinal))
            {
                return "exact";
            }
        }

        return "suffix";
    }

    /// <summary>多 host 同 norm id 时选代表条：官方 lab 优先（provider id == canonical lab 前缀），否则字典序稳定首条。</summary>
    public static ModelsDevCandidate PickRepresentative(List<ModelsDevCandidate> cands)
    {
        ModelsDevCandidate best = cands[0];
        string bestKey = RepresentativeKey(best);
        for (int i = 1; i < cands.Count; i++)
        {
            string key = RepresentativeKey(cands[i]);
            if (string.Compare(key, bestKey, StringComparison.Ordinal) < 0)
            {
                best = cands[i];
                bestKey = key;
            }
        }

        return best;
    }

    private static string RepresentativeKey(ModelsDevCandidate c)
    {
        string canon = c.CanonicalModelId ?? string.Empty;
        string lab = string.Empty;
        int slash = canon.IndexOf('/');
        if (slash > 0)
        {
            lab = canon[..slash].Trim().ToLowerInvariant();
        }

        string provId = (c.ProviderId ?? string.Empty).Trim().ToLowerInvariant();
        string labFirst =
            (!string.IsNullOrEmpty(lab) && string.Equals(lab, provId, StringComparison.Ordinal))
                ? "0"
                : "1";
        return labFirst + "\u0000" + provId + "\u0000" + (c.ModelKey ?? string.Empty);
    }

    private static void ApplyRepresentative(
        DiscoveredProviderModel item,
        ModelsDevCandidate rep,
        string confidence
    )
    {
        item.MatchConfidence = confidence;
        item.MatchSource = rep.ProviderId;

        string? name = rep.Name?.Trim();
        if (!string.IsNullOrWhiteSpace(name))
        {
            item.DisplayNameHint = name;
        }

        if (rep.Context is int ctx)
        {
            if (ctx == ContextDirtyZero)
            {
                item.SuggestedContextTokens = null;
            }
            else if (ctx > ContextClampMax)
            {
                item.SuggestedContextTokens = ContextClampMax;
            }
            else if (ctx > 0)
            {
                item.SuggestedContextTokens = ctx;
            }
        }

        if (rep.Output is int output)
        {
            if (output <= 0)
            {
                item.SuggestedOutputTokens = null;
            }
            else if (output > OutputClampMax)
            {
                // 钳制并保留源值供 badge（P2 展示源值）。
                item.SuggestedOutputTokens = OutputClampMax;
            }
            else
            {
                item.SuggestedOutputTokens = output;
            }
        }

        if (rep.HasImageInput)
        {
            item.SuggestedVision = true;
        }

        if (rep.TemperatureIsFalse)
        {
            item.SuggestedTemperatureNull = true;
        }
    }

    /// <summary>从 models.dev v1 全量 JSON 构建快照（容忍缺字段/坏形状，单条失败跳过）。</summary>
    public static ModelsDevSnapshot BuildSnapshot(JsonElement root)
    {
        var snapshot = new ModelsDevSnapshot();
        if (root.ValueKind != JsonValueKind.Object)
        {
            return snapshot;
        }

        foreach (JsonProperty provProp in root.EnumerateObject())
        {
            string provId = provProp.Name;
            JsonElement prov = provProp.Value;
            if (prov.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string apiHost = string.Empty;
            if (
                prov.TryGetProperty("api", out JsonElement apiProp)
                && apiProp.ValueKind == JsonValueKind.String
            )
            {
                apiHost = HostOf(apiProp.GetString());
            }

            string provName = string.Empty;
            if (
                prov.TryGetProperty("name", out JsonElement nameProp)
                && nameProp.ValueKind == JsonValueKind.String
            )
            {
                provName = nameProp.GetString() ?? string.Empty;
            }

            if (
                !prov.TryGetProperty("models", out JsonElement modelsProp)
                || modelsProp.ValueKind != JsonValueKind.Object
            )
            {
                continue;
            }

            foreach (JsonProperty modelProp in modelsProp.EnumerateObject())
            {
                try
                {
                    string modelKey = modelProp.Name;
                    JsonElement m = modelProp.Value;
                    if (m.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string modelId = modelKey;
                    if (
                        m.TryGetProperty("id", out JsonElement idProp)
                        && idProp.ValueKind == JsonValueKind.String
                    )
                    {
                        string? idText = idProp.GetString();
                        if (!string.IsNullOrWhiteSpace(idText))
                        {
                            modelId = idText!;
                        }
                    }

                    string norm = NormalizeModelId(modelId);
                    if (string.IsNullOrEmpty(norm))
                    {
                        continue;
                    }

                    string? canon = null;
                    if (
                        m.TryGetProperty("canonical_model_id", out JsonElement canonProp)
                        && canonProp.ValueKind == JsonValueKind.String
                    )
                    {
                        canon = canonProp.GetString();
                    }

                    string? family = null;
                    if (
                        m.TryGetProperty("family", out JsonElement familyProp)
                        && familyProp.ValueKind == JsonValueKind.String
                    )
                    {
                        family = familyProp.GetString();
                    }

                    if (!string.IsNullOrWhiteSpace(family))
                    {
                        snapshot.Families.Add(NormalizeModelId(family));
                    }

                    string? displayName = null;
                    if (
                        m.TryGetProperty("name", out JsonElement displayProp)
                        && displayProp.ValueKind == JsonValueKind.String
                    )
                    {
                        displayName = displayProp.GetString();
                    }

                    int? context = null;
                    int? output = null;
                    if (
                        m.TryGetProperty("limit", out JsonElement limitProp)
                        && limitProp.ValueKind == JsonValueKind.Object
                    )
                    {
                        context = ReadIntOrNull(limitProp, "context");
                        output = ReadIntOrNull(limitProp, "output");
                    }

                    bool hasImage = false;
                    if (
                        m.TryGetProperty("modalities", out JsonElement modsProp)
                        && modsProp.ValueKind == JsonValueKind.Object
                        && modsProp.TryGetProperty("input", out JsonElement inputProp)
                        && inputProp.ValueKind == JsonValueKind.Array
                    )
                    {
                        foreach (JsonElement input in inputProp.EnumerateArray())
                        {
                            if (
                                input.ValueKind == JsonValueKind.String
                                && string.Equals(
                                    input.GetString()?.Trim(),
                                    "image",
                                    StringComparison.OrdinalIgnoreCase
                                )
                            )
                            {
                                hasImage = true;
                                break;
                            }
                        }
                    }

                    bool tempFalse = false;
                    if (m.TryGetProperty("temperature", out JsonElement tempProp))
                    {
                        tempFalse = tempProp.ValueKind == JsonValueKind.False;
                    }

                    var candidate = new ModelsDevCandidate(
                        provId,
                        modelKey,
                        modelId,
                        canon,
                        displayName,
                        context,
                        output,
                        hasImage,
                        tempFalse
                    );

                    snapshot.AddNorm(norm, candidate);
                    if (!string.IsNullOrWhiteSpace(canon))
                    {
                        string canonNorm = NormalizeModelId(canon);
                        if (!string.IsNullOrEmpty(canonNorm))
                        {
                            snapshot.AddCanonical(canonNorm, candidate);
                        }
                    }

                    if (!string.IsNullOrEmpty(apiHost))
                    {
                        snapshot.SetApiHost(provId, apiHost);
                    }

                    if (!string.IsNullOrWhiteSpace(provName))
                    {
                        snapshot.SetProviderName(provId, provName!);
                    }

                    snapshot.ProviderCountHint = -1; // 占位：真实计数由 Cache 层回填。
                }
                catch
                {
                    // 单条坏形状跳过。
                }
            }
        }

        return snapshot;
    }

    private static int? ReadIntOrNull(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v))
        {
            return v;
        }

        // 容忍 long/double 形状（超 int 即钳制信号，返回 null 由上层按缺失处理不够；
        // 此处钳制到 int.MaxValue，后续清洗再钳到业务上限）。
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long lv))
        {
            return lv > int.MaxValue ? int.MaxValue : (int)lv;
        }

        return null;
    }

    internal static bool NameFuzzyMatch(string? providerId, string? providerName, string? localName)
    {
        string a = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        string b = (providerName ?? string.Empty).Trim().ToLowerInvariant();
        string q = (localName ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q))
        {
            return false;
        }

        if (
            q.Contains(a, StringComparison.Ordinal)
            || a.Contains(q, StringComparison.Ordinal)
            || q.Contains(b, StringComparison.Ordinal)
            || b.Contains(q, StringComparison.Ordinal)
        )
        {
            // 空 providerId/name 时 Contains("", ...) 恒 true，需排除空串误判。
            if (
                !string.IsNullOrEmpty(a)
                && (
                    q.Contains(a, StringComparison.Ordinal)
                    || a.Contains(q, StringComparison.Ordinal)
                )
            )
            {
                return true;
            }

            if (
                !string.IsNullOrEmpty(b)
                && (
                    q.Contains(b, StringComparison.Ordinal)
                    || b.Contains(q, StringComparison.Ordinal)
                )
            )
            {
                return true;
            }
        }

        var qt = Tokenize(q);
        if (qt.Count == 0)
        {
            return false;
        }

        var pt = Tokenize(a + " " + b);
        foreach (string t in qt)
        {
            if (pt.Contains(t))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> Tokenize(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            char c = i < text.Length ? text[i] : ' ';
            bool isWord = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
            if (isWord)
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                string token = text.Substring(start, i - start);
                if (token.Length >= 4)
                {
                    set.Add(token);
                }

                start = -1;
            }
        }

        return set;
    }
}

/// <summary>快照索引容器（norm/canonical/family/apiHost/providerName）。</summary>
public sealed class ModelsDevSnapshot
{
    private readonly Dictionary<string, List<ModelsDevCandidate>> _normIndex =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ModelsDevCandidate>> _canonIndex =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _apiHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _providerNames =
        new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Families { get; } = new(StringComparer.Ordinal);

    /// <summary>Cache 层回填的 provider/model 计数（Mapper 构建时为 -1/按需统计）。</summary>
    public int ProviderCountHint { get; set; }

    public bool IsEmpty => _normIndex.Count == 0;

    public void AddNorm(string norm, ModelsDevCandidate candidate)
    {
        if (!_normIndex.TryGetValue(norm, out var list))
        {
            list = new List<ModelsDevCandidate>();
            _normIndex[norm] = list;
        }

        list.Add(candidate);
    }

    public void AddCanonical(string canonNorm, ModelsDevCandidate candidate)
    {
        if (!_canonIndex.TryGetValue(canonNorm, out var list))
        {
            list = new List<ModelsDevCandidate>();
            _canonIndex[canonNorm] = list;
        }

        list.Add(candidate);
    }

    public void SetApiHost(string providerId, string host)
    {
        _apiHosts[providerId] = host;
    }

    public void SetProviderName(string providerId, string name)
    {
        _providerNames[providerId] = name;
    }

    public List<ModelsDevCandidate> FindByNorm(string norm)
    {
        return _normIndex.TryGetValue(norm, out var list)
            ? new List<ModelsDevCandidate>(list)
            : new List<ModelsDevCandidate>();
    }

    public List<ModelsDevCandidate> FindByCanonicalNorm(string canonNorm)
    {
        return _canonIndex.TryGetValue(canonNorm, out var list)
            ? new List<ModelsDevCandidate>(list)
            : new List<ModelsDevCandidate>();
    }

    public List<ModelsDevCandidate> FindByNormAndApiHost(string norm, string apiHost)
    {
        var result = new List<ModelsDevCandidate>();
        if (!_normIndex.TryGetValue(norm, out var list))
        {
            return result;
        }

        foreach (ModelsDevCandidate c in list)
        {
            if (
                _apiHosts.TryGetValue(c.ProviderId, out string? host)
                && string.Equals(host, apiHost, StringComparison.OrdinalIgnoreCase)
            )
            {
                result.Add(c);
            }
        }

        return result;
    }

    public List<ModelsDevCandidate> FindByNormAndNameFuzzy(
        string norm,
        string? localProviderId,
        string? localNameA,
        string? localNameB
    )
    {
        var result = new List<ModelsDevCandidate>();
        if (!_normIndex.TryGetValue(norm, out var list))
        {
            return result;
        }

        string localName = localNameA ?? localNameB ?? string.Empty;
        foreach (ModelsDevCandidate c in list)
        {
            _providerNames.TryGetValue(c.ProviderId, out string? provName);
            if (ModelsDevMapper.NameFuzzyMatch(c.ProviderId, provName, localName))
            {
                result.Add(c);
                continue;
            }

            // providerId 自身亦参与模糊（如本地 Name 与远端 id 同词）。
            if (ModelsDevMapper.NameFuzzyMatch(localProviderId, localName, c.ProviderId))
            {
                result.Add(c);
            }
        }

        return result;
    }
}

/// <summary>快照单条候选（代表条选择与建议值来源）。</summary>
public sealed class ModelsDevCandidate
{
    public ModelsDevCandidate(
        string providerId,
        string modelKey,
        string modelId,
        string? canonicalModelId,
        string? name,
        int? context,
        int? output,
        bool hasImageInput,
        bool temperatureIsFalse
    )
    {
        ProviderId = providerId;
        ModelKey = modelKey;
        ModelId = modelId;
        CanonicalModelId = canonicalModelId;
        Name = name;
        Context = context;
        Output = output;
        HasImageInput = hasImageInput;
        TemperatureIsFalse = temperatureIsFalse;
    }

    public string ProviderId { get; }

    public string ModelKey { get; }

    public string ModelId { get; }

    public string? CanonicalModelId { get; }

    public string? Name { get; }

    public int? Context { get; }

    public int? Output { get; }

    public bool HasImageInput { get; }

    public bool TemperatureIsFalse { get; }
}
