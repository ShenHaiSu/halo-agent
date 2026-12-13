using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.ModelCatalog;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// P3 Import 默认值接管单测：手动值神圣不可侵犯（仅仍等于旧魔法数时才填入）。
/// 覆盖：默认值被填入 / 手动值不覆盖（逐字段） / Temperature=null 置空 /
/// 缺建议回退旧魔法数 / 非法建议值钳制 / 非 exact-suffix 不填入 / 二次引入不复写。
/// </summary>
public sealed class ProviderModelImportEnrichTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapFile;

    public ProviderModelImportEnrichTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloCatalogEnrich_{Guid.NewGuid():N}");
        _bootstrapFile = Path.Combine(
            Path.GetTempPath(),
            $"HaloCatalogEnrichBootstrap_{Guid.NewGuid():N}.json"
        );
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }

            if (File.Exists(_bootstrapFile))
            {
                File.Delete(_bootstrapFile);
            }
        }
        catch
        {
            // 忽略临时目录清理竞态
        }
    }

    private (ProviderModelCatalogService service, string providerId) CreateService()
    {
        var storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
        var proxyHub = new HaloHttpClientFactory();
        var providerConfigService = new ProviderConfigService(storage, proxyHub);
        var ignoreStore = new ModelCatalogIgnoreStore(storage);
        var service = new ProviderModelCatalogService(providerConfigService, proxyHub, ignoreStore);

        var saved = providerConfigService.UpsertProvider(
            new ProviderConfig
            {
                Id = "provider-demo",
                Name = "Demo",
                BaseUrl = "https://api.openai.com/v1",
                Models = new List<ModelConfig>()
            }
        );
        string providerId = saved.Providers.First(p => p.Id == "provider-demo").Id;
        return (service, providerId);
    }

    private static ModelsDevSuggestion Suggest(
        string confidence = "exact",
        int? context = 200000,
        int? output = 8000,
        bool? vision = true,
        bool? tempNull = null,
        string? hint = "GPT-4o Demo"
    )
    {
        return new ModelsDevSuggestion
        {
            DisplayNameHint = hint,
            SuggestedContextTokens = context,
            SuggestedOutputTokens = output,
            SuggestedVision = vision,
            SuggestedTemperatureNull = tempNull,
            MatchConfidence = confidence,
            MatchSource = "openai"
        };
    }

    private static ModelConfig GetAdded(
        ProvidersConfigDocument doc,
        string providerId,
        string modelId
    )
    {
        var provider = doc.Providers.First(p => p.Id == providerId);
        return provider.Models.First(m => m.Id == modelId);
    }

    [Fact]
    public void Import_ExactSuggestion_ShouldFillDefaults()
    {
        var (service, providerId) = CreateService();

        var saved = service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "gpt-4o" },
                Suggestions = new Dictionary<string, ModelsDevSuggestion> { ["gpt-4o"] = Suggest() }
            }
        );

        var added = GetAdded(saved, providerId, "gpt-4o");
        Assert.Equal(200000, added.MaxContextTokens);
        Assert.Equal(8000, added.MaxOutputTokens);
        Assert.True(added.SupportsVision);
        Assert.Equal(0.2, added.Temperature);
        Assert.Equal("GPT-4o Demo", added.DisplayName);
        // Protocol / MaxImagesPerTurn / VisionDetail 永远不动。
        Assert.Equal(LlmProtocolType.Chat, added.Protocol);
        Assert.Equal(4, added.MaxImagesPerTurn);
        Assert.Equal("high", added.VisionDetail);
    }

    [Fact]
    public void Import_TemperatureNull_ShouldSetNull()
    {
        var (service, providerId) = CreateService();

        var saved = service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "reasoner" },
                Suggestions = new Dictionary<string, ModelsDevSuggestion>
                {
                    ["reasoner"] = Suggest(tempNull: true)
                }
            }
        );

        var added = GetAdded(saved, providerId, "reasoner");
        Assert.Null(added.Temperature);
    }

    [Fact]
    public void Import_NoSuggestions_ShouldFallbackToMagic()
    {
        var (service, providerId) = CreateService();

        var saved = service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "bare-model" }
            }
        );

        var added = GetAdded(saved, providerId, "bare-model");
        Assert.Equal(128000, added.MaxContextTokens);
        Assert.Equal(4096, added.MaxOutputTokens);
        Assert.False(added.SupportsVision);
        Assert.Equal(0.2, added.Temperature);
        Assert.Equal("bare-model", added.DisplayName);
        Assert.Equal(LlmProtocolType.Chat, added.Protocol);
    }

    [Fact]
    public void Import_NonAutoConfidence_ShouldNotFill()
    {
        foreach (string confidence in new[] { "canonical", "family", "none", "whatever" })
        {
            var (service, providerId) = CreateService();
            string modelId = $"m-{confidence}";

            var saved = service.Import(
                new ImportDiscoveredModelsRequest
                {
                    ProviderId = providerId,
                    ModelIds = new List<string> { modelId },
                    Suggestions = new Dictionary<string, ModelsDevSuggestion>
                    {
                        [modelId] = Suggest(confidence: confidence)
                    }
                }
            );

            var added = GetAdded(saved, providerId, modelId);
            Assert.Equal(128000, added.MaxContextTokens);
            Assert.Equal(4096, added.MaxOutputTokens);
            Assert.False(added.SupportsVision);
            Assert.Equal(0.2, added.Temperature);
            Assert.Equal(modelId, added.DisplayName);
        }
    }

    [Fact]
    public void Import_DirtySuggestions_ShouldClampOrDrop()
    {
        var (service, providerId) = CreateService();

        var saved = service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "dirty-zero", "dirty-huge" },
                Suggestions = new Dictionary<string, ModelsDevSuggestion>
                {
                    // context=0 丢弃（用默认）、output 超限钳制。
                    ["dirty-zero"] = Suggest(context: 0, output: 999999),
                    // context 超 10M 钳制、output=0 丢弃。
                    ["dirty-huge"] = Suggest(context: 50_000_000, output: 0)
                }
            }
        );

        var zero = GetAdded(saved, providerId, "dirty-zero");
        Assert.Equal(128000, zero.MaxContextTokens);
        Assert.Equal(256000, zero.MaxOutputTokens);

        var huge = GetAdded(saved, providerId, "dirty-huge");
        Assert.Equal(10_000_000, huge.MaxContextTokens);
        Assert.Equal(4096, huge.MaxOutputTokens);
    }

    [Fact]
    public void ApplySuggestion_ManualValues_ShouldNotOverwrite()
    {
        // 逐字段：用户改过的值（与魔法数不同）一律保留。
        var manual = new ModelConfig
        {
            Id = "m-manual",
            DisplayName = "我的别名",
            Protocol = LlmProtocolType.Chat,
            MaxContextTokens = 50000,
            MaxOutputTokens = 2000,
            Temperature = 0.7,
            Enabled = true,
            SupportsVision = true,
            MaxImagesPerTurn = 4,
            VisionDetail = "high",
            IncludeReasoningInHistory = true,
            ThinkTagMode = ThinkTagMode.Auto
        };

        ProviderModelCatalogService.ApplySuggestionOrDefault(manual, Suggest());

        Assert.Equal(50000, manual.MaxContextTokens);
        Assert.Equal(2000, manual.MaxOutputTokens);
        Assert.Equal(0.7, manual.Temperature);
        Assert.Equal("我的别名", manual.DisplayName);
        Assert.True(manual.SupportsVision);
        Assert.Equal(LlmProtocolType.Chat, manual.Protocol);
        Assert.Equal(4, manual.MaxImagesPerTurn);
        Assert.Equal("high", manual.VisionDetail);
    }

    [Fact]
    public void ApplySuggestion_VisionFalse_ShouldNotCloseOpened()
    {
        var opened = new ModelConfig
        {
            Id = "m-opened",
            DisplayName = "m-opened",
            MaxContextTokens = 128000,
            MaxOutputTokens = 4096,
            Temperature = 0.2,
            SupportsVision = true
        };

        // 建议无图（null）不关闭用户已开的。
        ProviderModelCatalogService.ApplySuggestionOrDefault(opened, Suggest(vision: null));
        Assert.True(opened.SupportsVision);

        var closed = new ModelConfig
        {
            Id = "m-closed",
            DisplayName = "m-closed",
            MaxContextTokens = 128000,
            MaxOutputTokens = 4096,
            Temperature = 0.2,
            SupportsVision = false
        };

        // 建议无图时保持关闭。
        ProviderModelCatalogService.ApplySuggestionOrDefault(closed, Suggest(vision: null));
        Assert.False(closed.SupportsVision);
    }

    [Fact]
    public void Import_SecondImport_ShouldNotOverwriteManual()
    {
        var (service, providerId) = CreateService();

        service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "gpt-4o" },
                Suggestions = new Dictionary<string, ModelsDevSuggestion> { ["gpt-4o"] = Suggest() }
            }
        );

        // 模拟用户手动改值后二次引入同一模型：已存在路径只翻 Enabled，不复写手动值。
        var saved = service.Import(
            new ImportDiscoveredModelsRequest
            {
                ProviderId = providerId,
                ModelIds = new List<string> { "gpt-4o" },
                Suggestions = new Dictionary<string, ModelsDevSuggestion>
                {
                    ["gpt-4o"] = Suggest(context: 999999, output: 999999)
                }
            }
        );

        var kept = GetAdded(saved, providerId, "gpt-4o");
        Assert.Equal(200000, kept.MaxContextTokens);
        Assert.Equal(8000, kept.MaxOutputTokens);
    }
}

/// <summary>
/// P3 桥兼容与持久化红线：旧请求（无 suggestions）反序列化不炸；providers.json 永不出现 suggested* 字段。
/// </summary>
public sealed class ProviderModelImportSuggestionsContractTests
{
    [Fact]
    public void Deserialize_LegacyRequest_WithoutSuggestions_ShouldNotThrow()
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<ImportDiscoveredModelsRequest>(
            "{\"providerId\":\"p\",\"modelIds\":[\"m\"]}",
            HaloJsonOptions.IndentedCamelCase
        );

        Assert.NotNull(request);
        Assert.Equal("p", request!.ProviderId);
        Assert.Null(request.Suggestions);
    }

    [Fact]
    public void Deserialize_Request_WithSuggestions_ShouldUseCamelCase()
    {
        var request = System.Text.Json.JsonSerializer.Deserialize<ImportDiscoveredModelsRequest>(
            "{\"providerId\":\"p\",\"modelIds\":[\"m\"],\"suggestions\":{\"m\":{\"displayNameHint\":\"M\",\"suggestedContextTokens\":200000,\"suggestedVision\":true,\"matchConfidence\":\"exact\"}}}",
            HaloJsonOptions.IndentedCamelCase
        );

        Assert.NotNull(request?.Suggestions);
        var s = request!.Suggestions!["m"];
        Assert.Equal("M", s.DisplayNameHint);
        Assert.Equal(200000, s.SuggestedContextTokens);
        Assert.True(s.SuggestedVision);
        Assert.Equal("exact", s.MatchConfidence);
    }

    [Fact]
    public void ProvidersDocument_Serialization_HasNoSuggestedFields()
    {
        var doc = new ProvidersConfigDocument
        {
            ActiveProviderId = "p",
            ActiveModelId = "m",
            Providers = new List<ProviderConfig>
            {
                new()
                {
                    Id = "p",
                    Models = new List<ModelConfig>
                    {
                        new()
                        {
                            Id = "m",
                            DisplayName = "m",
                            MaxContextTokens = 200000,
                            MaxOutputTokens = 8000,
                            Temperature = null,
                            SupportsVision = true
                        }
                    }
                }
            }
        };

        string json = System.Text.Json.JsonSerializer.Serialize(
            doc,
            HaloJsonOptions.IndentedCamelCase
        );

        Assert.DoesNotContain("suggested", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("matchConfidence", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"maxContextTokens\"", json);
    }
}
