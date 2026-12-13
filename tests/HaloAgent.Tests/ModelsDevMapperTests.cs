using System.Text.Json;
using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;
using Host.Desktop.ModelCatalog.ModelsDev;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// P1 ModelsDevMapper 单测：exact/suffix/canonical/family/none 四路 + 脏清洗四项 + 马甲归一。
/// </summary>
public sealed class ModelsDevMapperTests
{
    private sealed class ModelSpec
    {
        public ModelSpec(string key, string? id = null)
        {
            Key = key;
            Id = id;
        }

        public string Key { get; }

        public string? Id { get; set; }

        public string? Canon { get; set; }

        public string? Family { get; set; }

        public int? Ctx { get; set; }

        public int? Output { get; set; }

        public string[]? InputMods { get; set; }

        public bool? TempFalse { get; set; }

        public string? DisplayName { get; set; }
    }

    private static ModelsDevSnapshot BuildSnapshot(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ModelsDevMapper.BuildSnapshot(doc.RootElement);
    }

    private static ModelSpec M(
        string key,
        string? id = null,
        string? canon = null,
        string? family = null,
        int? ctx = null,
        int? output = null,
        string[]? inputMods = null,
        bool? tempFalse = null,
        string? displayName = null
    )
    {
        return new ModelSpec(key, id)
        {
            Canon = canon,
            Family = family,
            Ctx = ctx,
            Output = output,
            InputMods = inputMods,
            TempFalse = tempFalse,
            DisplayName = displayName
        };
    }

    private static string ProviderJson(
        string providerId,
        string? api,
        string? name,
        params ModelSpec[] models
    )
    {
        var parts = new List<string>();
        foreach (ModelSpec m in models)
        {
            var fields = new List<string> { $"\"id\": {JsonSerializer.Serialize(m.Id ?? m.Key)}" };
            if (m.Canon != null)
            {
                fields.Add($"\"canonical_model_id\": {JsonSerializer.Serialize(m.Canon)}");
            }

            if (m.Family != null)
            {
                fields.Add($"\"family\": {JsonSerializer.Serialize(m.Family)}");
            }

            if (m.DisplayName != null)
            {
                fields.Add($"\"name\": {JsonSerializer.Serialize(m.DisplayName)}");
            }

            if (m.Ctx.HasValue || m.Output.HasValue)
            {
                var lim = new List<string>();
                if (m.Ctx.HasValue)
                {
                    lim.Add($"\"context\": {m.Ctx.Value}");
                }

                if (m.Output.HasValue)
                {
                    lim.Add($"\"output\": {m.Output.Value}");
                }

                fields.Add($"\"limit\": {{{string.Join(",", lim)}}}");
            }

            if (m.InputMods != null)
            {
                fields.Add(
                    $"\"modalities\": {{\"input\": [{string.Join(",", m.InputMods.Select(x => JsonSerializer.Serialize(x)))}]}}"
                );
            }

            if (m.TempFalse.HasValue)
            {
                fields.Add($"\"temperature\": {(m.TempFalse.Value ? "false" : "true")}");
            }

            parts.Add($"\"{m.Key}\": {{{string.Join(",", fields)}}}");
        }

        string apiPart = api == null ? string.Empty : $"\"api\": {JsonSerializer.Serialize(api)},";
        string namePart =
            name == null ? string.Empty : $"\"name\": {JsonSerializer.Serialize(name)},";
        return $"{{\"{providerId}\": {{{apiPart}{namePart}\"id\": {JsonSerializer.Serialize(providerId)},\"models\": {{{string.Join(",", parts)}}}}}}}";
    }

    private static ProviderConfig LocalProvider(
        string baseUrl = "https://api.openai.com/v1",
        string name = "Demo"
    )
    {
        return new ProviderConfig
        {
            Id = "local",
            Name = name,
            BaseUrl = baseUrl
        };
    }

    private static List<DiscoveredProviderModel> Discovered(params string[] ids)
    {
        return ids.Select(id => new DiscoveredProviderModel { Id = id }).ToList();
    }

    [Fact]
    public void Normalize_ShouldStripPrefixCaseAndSpaces()
    {
        Assert.Equal("deepseek-chat", ModelsDevMapper.NormalizeModelId("  DeepSeek-Chat  "));
        Assert.Equal(
            "deepseek-v3.2",
            ModelsDevMapper.NormalizeModelId("Pro/deepseek-ai/DeepSeek-V3.2")
        );
        Assert.Equal("d1-latest", ModelsDevMapper.NormalizeModelId("~liquid/d1-latest"));
        Assert.Equal(
            "d1-ultra-latest",
            ModelsDevMapper.NormalizeModelId("~liquid/d1-ultra-latest")
        );
        Assert.Equal("abc", ModelsDevMapper.NormalizeModelId("a b\tc"));
        Assert.Equal(string.Empty, ModelsDevMapper.NormalizeModelId("   "));
    }

    [Fact]
    public void Enrich_L1HostMatch_ShouldBeExact()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "openai",
                "https://api.openai.com/v1",
                "OpenAI",
                M(
                    "gpt-5",
                    "gpt-5",
                    family: "gpt",
                    ctx: 400000,
                    output: 128000,
                    inputMods: new[] { "text" },
                    tempFalse: false,
                    displayName: "GPT 5"
                )
            )
        );
        var list = Discovered("gpt-5");
        ModelsDevMapper.Enrich(list, LocalProvider("https://api.openai.com/v1/chat"), snap);

        Assert.Equal("exact", list[0].MatchConfidence);
        Assert.Equal("openai", list[0].MatchSource);
        Assert.Equal(400000, list[0].SuggestedContextTokens);
        Assert.Equal("GPT 5", list[0].DisplayNameHint);
    }

    [Fact]
    public void Enrich_HostPrefixedId_ShouldBeSuffix()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "deepseek",
                "https://api.deepseek.com/v1",
                "DeepSeek",
                M(
                    "deepseek-chat",
                    "deepseek/deepseek-chat",
                    family: "deepseek",
                    ctx: 128000,
                    output: 8000,
                    inputMods: new[] { "text" },
                    displayName: "DeepSeek Chat"
                )
            )
        );
        var list = Discovered("deepseek-chat");
        ModelsDevMapper.Enrich(list, LocalProvider("https://api.deepseek.com/v1"), snap);

        Assert.Equal("suffix", list[0].MatchConfidence);
        Assert.Equal("deepseek", list[0].MatchSource);
    }

    [Fact]
    public void Enrich_CanonicalFallback_ShouldBeSuffix()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "moonshotai",
                "https://api.moonshot.ai/v1",
                "Moonshot",
                M(
                    "kimi-k2.6",
                    "kimi/kimi-k2.6",
                    canon: "moonshotai/kimi-k2.6",
                    family: "kimi",
                    ctx: 256000,
                    output: 64000,
                    inputMods: new[] { "text" },
                    displayName: "Kimi K2.6"
                )
            )
        );
        // 本地 id 恰好等于 canonical 归一后的形态，但库内无同 norm id。
        var list = Discovered("moonshotai/kimi-k2.6");
        var provider = LocalProvider("https://gateway.example.com/v1", "Example Gateway");
        ModelsDevMapper.Enrich(list, provider, snap);

        // norm("moonshotai/kimi-k2.6") == "kimi-k2.6"，L3a 全库反查命中 → suffix（非 canonical 路径）。
        Assert.Equal("suffix", list[0].MatchConfidence);
    }

    [Fact]
    public void Enrich_CanonicalOnly_ShouldBeCanonical()
    {
        // 库内模型 id 与本地完全不同 norm，仅 canonical 归一命中。
        var snap = BuildSnapshot(
            ProviderJson(
                "labhost",
                "https://api.labhost.example/v1",
                "Lab",
                M(
                    "vendor-alias-xyz",
                    "vendor-alias-xyz",
                    canon: "myorg/my-model",
                    family: "myfamily",
                    ctx: 100000,
                    output: 8000,
                    inputMods: new[] { "text" },
                    displayName: "My Model"
                )
            )
        );
        var list = Discovered("myorg/my-model");
        ModelsDevMapper.Enrich(list, LocalProvider("https://other.example/v1", "Other"), snap);

        Assert.Equal("canonical", list[0].MatchConfidence);
        Assert.Equal("labhost", list[0].MatchSource);
    }

    [Fact]
    public void Enrich_FamilyOnly_ShouldBeFamilyWithoutSuggestion()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "somehost",
                "https://api.somehost.example/v1",
                "Some",
                M(
                    "other-model",
                    "other-model",
                    family: "gpt",
                    ctx: 100000,
                    output: 8000,
                    inputMods: new[] { "text" },
                    displayName: "Other"
                )
            )
        );
        var familyList = Discovered("gpt");
        ModelsDevMapper.Enrich(
            familyList,
            LocalProvider("https://other.example/v1", "Other"),
            snap
        );

        Assert.Equal("family", familyList[0].MatchConfidence);
        Assert.Null(familyList[0].SuggestedContextTokens);

        var unknown = Discovered("no-such-model-xyz-123");
        ModelsDevMapper.Enrich(unknown, LocalProvider("https://other.example/v1", "Other"), snap);
        Assert.Equal("none", unknown[0].MatchConfidence);
    }

    [Fact]
    public void Enrich_UnknownId_ShouldBeNone()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "openai",
                "https://api.openai.com/v1",
                "OpenAI",
                M(
                    "gpt-5",
                    "gpt-5",
                    family: "gpt",
                    ctx: 400000,
                    output: 128000,
                    inputMods: new[] { "text" },
                    tempFalse: false,
                    displayName: "GPT 5"
                )
            )
        );
        var list = Discovered("no-such-model-xyz-123");
        ModelsDevMapper.Enrich(list, LocalProvider(), snap);

        Assert.Equal("none", list[0].MatchConfidence);
        Assert.Null(list[0].MatchSource);
        Assert.Null(list[0].SuggestedContextTokens);
    }

    [Fact]
    public void Enrich_ContextZero_ShouldDropToNull()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "digitalocean",
                "https://api.digitalocean.example/v1",
                "DO",
                M(
                    "openai-gpt-image-1",
                    "openai-gpt-image-1",
                    canon: "openai/gpt-image-1",
                    family: "gpt-image",
                    ctx: 0,
                    output: 0,
                    inputMods: new[] { "text", "image" },
                    tempFalse: true,
                    displayName: "GPT Image 1"
                )
            )
        );
        var list = Discovered("openai-gpt-image-1");
        ModelsDevMapper.Enrich(
            list,
            LocalProvider("https://api.digitalocean.example/v1", "DO"),
            snap
        );

        Assert.Null(list[0].SuggestedContextTokens);
        Assert.Null(list[0].SuggestedOutputTokens);
    }

    [Fact]
    public void Enrich_ContextOver10M_ShouldClamp()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "qiniu-ai",
                "https://api.qiniu.example/v1",
                "Qiniu",
                M(
                    "kling-v2-6",
                    "kling-v2-6",
                    family: "kling",
                    ctx: 99999999,
                    output: 8000,
                    inputMods: new[] { "text" },
                    displayName: "Kling"
                )
            )
        );
        var list = Discovered("kling-v2-6");
        ModelsDevMapper.Enrich(list, LocalProvider("https://api.qiniu.example/v1", "Qiniu"), snap);

        Assert.Equal(ModelsDevMapper.ContextClampMax, list[0].SuggestedContextTokens);
    }

    [Fact]
    public void Enrich_OutputOver256K_ShouldClamp()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "orcarouter",
                "https://api.orcarouter.example/v1",
                "Orca",
                M(
                    "kimi-k3",
                    "kimi/kimi-k3",
                    family: "kimi",
                    ctx: 1048576,
                    output: 1048576,
                    inputMods: new[] { "text", "image" },
                    tempFalse: true,
                    displayName: "Kimi K3"
                )
            )
        );
        var list = Discovered("kimi-k3");
        ModelsDevMapper.Enrich(
            list,
            LocalProvider("https://api.orcarouter.example/v1", "Orca"),
            snap
        );

        Assert.Equal(ModelsDevMapper.OutputClampMax, list[0].SuggestedOutputTokens);
        Assert.Equal(true, list[0].SuggestedVision);
        Assert.Equal(true, list[0].SuggestedTemperatureNull);
    }

    [Fact]
    public void Enrich_TemperatureFalse_ShouldSuggestNull()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "h",
                "https://api.h.example/v1",
                "H",
                M(
                    "r1",
                    "r1",
                    family: "r",
                    ctx: 128000,
                    output: 8000,
                    inputMods: new[] { "text" },
                    tempFalse: true,
                    displayName: "R1"
                )
            )
        );
        var list = Discovered("r1");
        ModelsDevMapper.Enrich(list, LocalProvider("https://api.h.example/v1", "H"), snap);

        Assert.Equal(true, list[0].SuggestedTemperatureNull);
    }

    [Fact]
    public void Enrich_ImageInput_ShouldSuggestVision()
    {
        var snap = BuildSnapshot(
            ProviderJson(
                "h",
                "https://api.h.example/v1",
                "H",
                M(
                    "v1",
                    "v1",
                    family: "v",
                    ctx: 128000,
                    output: 8000,
                    inputMods: new[] { "text", "image" },
                    displayName: "V1"
                )
            )
        );
        var list = Discovered("v1");
        ModelsDevMapper.Enrich(list, LocalProvider("https://api.h.example/v1", "H"), snap);

        Assert.Equal(true, list[0].SuggestedVision);
    }

    [Fact]
    public void Enrich_LabFirst_ShouldPreferOfficialLab()
    {
        // 同 norm 被两家收录：官方 lab（provider id == canonical lab 前缀）优先。
        string json =
            "{\"openai\": {\"api\": \"https://api.openai.com/v1\", \"name\": \"OpenAI\", \"id\": \"openai\", \"models\": {\"gpt-5\": {\"id\": \"gpt-5\", \"canonical_model_id\": \"openai/gpt-5\", \"name\": \"GPT 5\", \"limit\": {\"context\": 400000, \"output\": 1000}}}},"
            + "\"reseller\": {\"api\": \"https://api.reseller.example/v1\", \"name\": \"Reseller\", \"id\": \"reseller\", \"models\": {\"gpt-5\": {\"id\": \"gpt-5\", \"canonical_model_id\": \"openai/gpt-5\", \"name\": \"GPT 5 Resold\", \"limit\": {\"context\": 1000, \"output\": 1000}}}}}";
        var snap = BuildSnapshot(json);
        var list = Discovered("gpt-5");
        ModelsDevMapper.Enrich(
            list,
            LocalProvider("https://unrelated.example/v1", "Unrelated"),
            snap
        );

        Assert.Equal("openai", list[0].MatchSource);
        Assert.Equal(400000, list[0].SuggestedContextTokens);
    }

    [Fact]
    public void Enrich_EmptySnapshot_ShouldKeepBare()
    {
        var snap = new ModelsDevSnapshot();
        var list = Discovered("gpt-5");
        ModelsDevMapper.Enrich(list, LocalProvider(), snap);

        Assert.Equal("none", list[0].MatchConfidence);
        Assert.Null(list[0].SuggestedContextTokens);
    }
}
