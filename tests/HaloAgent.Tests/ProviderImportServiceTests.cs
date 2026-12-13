using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using HaloAgent.Services;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Services;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// 导入编排单测：baseUrl 去重复写、model 三态与过滤、用量去重与重映射、令牌过期、DPAPI 落盘。
/// </summary>
public sealed class ProviderImportServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapFile;
    private readonly StoragePathManager _storage;
    private readonly ProviderConfigService _providerConfig;
    private readonly UsageMetricsService _usage;
    private readonly ProviderImportService _import;

    public ProviderImportServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloImport_{Guid.NewGuid():N}");
        _bootstrapFile = Path.Combine(
            Path.GetTempPath(),
            $"HaloImportBootstrap_{Guid.NewGuid():N}.json"
        );
        Directory.CreateDirectory(_tempRoot);
        _storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
        _providerConfig = new ProviderConfigService(_storage, new HaloHttpClientFactory());
        _usage = new UsageMetricsService(_storage);
        _import = new ProviderImportService(_providerConfig, _usage);
    }

    public void Dispose()
    {
        _usage.Dispose();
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

    [Fact]
    public void ApplyImport_WithSameBaseUrl_ShouldOverwriteAndKeepLocalId()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var request = new ApplyImportRequest
        {
            ManifestToken = manifest.ManifestToken,
            Providers = manifest
                .Providers.Select(p => new ApplyProviderRequest
                {
                    TempId = p.TempId,
                    ApiKey = "sk-new-key-imported-0001",
                    ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                })
                .ToList()
        };

        ProvidersConfigDocument saved = _import.ApplyAsync(request);

        var provider = Assert.Single(saved.Providers);
        Assert.Equal("local-1", provider.Id);
        Assert.Equal("导入后别名", provider.Name);
        Assert.Equal(2, provider.Models.Count);
        Assert.True(provider.HasApiKey);
    }

    [Fact]
    public void ApplyImport_WithNewBaseUrl_ShouldCreateProvider()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://local.example.com/v1");
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var request = new ApplyImportRequest
        {
            ManifestToken = manifest.ManifestToken,
            Providers = manifest
                .Providers.Select(p => new ApplyProviderRequest
                {
                    TempId = p.TempId,
                    ApiKey = "sk-new-key-0002",
                    ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                })
                .ToList()
        };

        ProvidersConfigDocument saved = _import.ApplyAsync(request);

        Assert.Equal(2, saved.Providers.Count);
        var created = saved.Providers.First(p => p.BaseUrl == "https://api.openai.com/v1");
        Assert.NotEqual("local-1", created.Id);
    }

    [Fact]
    public void ManifestModelRelations_ShouldMarkNewAndOverlap()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();

        var provider = Assert.Single(manifest.Providers);
        // 本地已有 gpt-4o → overlap；o3-mini 仅文件内有 → new。
        Assert.Equal("overlap", provider.Models[0].Relation);
        Assert.Equal("new", provider.Models[1].Relation);
        Assert.All(provider.Models, m => Assert.True(m.DefaultAction));
    }

    [Fact]
    public void ApplyImport_WithFilteredModels_ShouldOnlyWriteSelected()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var request = new ApplyImportRequest
        {
            ManifestToken = manifest.ManifestToken,
            Providers = manifest
                .Providers.Select(p => new ApplyProviderRequest
                {
                    TempId = p.TempId,
                    ApiKey = "sk-new-key-0003",
                    ImportedModelIds = new List<string> { "gpt-4o" }
                })
                .ToList()
        };

        ProvidersConfigDocument saved = _import.ApplyAsync(request);

        var provider = Assert.Single(saved.Providers);
        Assert.Single(provider.Models);
        Assert.Equal("gpt-4o", provider.Models[0].Id);
    }

    [Fact]
    public void ApplyImport_WithUncheckedOverlapModel_ShouldKeepLocalVersion()
    {
        // 本地独有模型 local-only 应始终保留；未勾选的 overlap 也保留本地版本。
        _providerConfig.SaveProvidersConfig(
            new ProvidersConfigDocument
            {
                ActiveProviderId = "local-1",
                ActiveModelId = "gpt-4o",
                Providers = new List<ProviderConfig>
                {
                    new()
                    {
                        Id = "local-1",
                        Name = "本地服务商",
                        Enabled = true,
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "sk-local-existing-1234",
                        Models = new List<ModelConfig>
                        {
                            new()
                            {
                                Id = "gpt-4o",
                                DisplayName = "本地 GPT-4o",
                                Enabled = false
                            },
                            new()
                            {
                                Id = "local-only",
                                DisplayName = "本地独有",
                                Enabled = true
                            }
                        }
                    }
                }
            }
        );
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var request = new ApplyImportRequest
        {
            ManifestToken = manifest.ManifestToken,
            Providers = manifest
                .Providers.Select(p => new ApplyProviderRequest
                {
                    TempId = p.TempId,
                    ApiKey = "sk-new-key-keep-0009",
                    // 只勾选 new 的 o3-mini，未勾选 overlap 的 gpt-4o。
                    ImportedModelIds = new List<string> { "o3-mini" }
                })
                .ToList()
        };

        ProvidersConfigDocument saved = _import.ApplyAsync(request);

        var provider = Assert.Single(saved.Providers);
        Assert.Equal(3, provider.Models.Count);
        // 未勾选的 overlap 保留本地版本（沿用本地 DisplayName，而非导出定义）。
        var gpt = provider.Models.Single(m => m.Id == "gpt-4o");
        Assert.Equal("本地 GPT-4o", gpt.DisplayName);
        // 本地独有模型保留。
        Assert.Contains(provider.Models, m => m.Id == "local-only");
        // 勾选的 new 用导出覆盖。
        Assert.Contains(provider.Models, m => m.Id == "o3-mini");
    }

    [Fact]
    public void ApplyImport_ShouldPreserveUsageRequestDatesAcrossDays()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        var document = BuildExportDocument();
        document.Usage = new List<UsageExportRow>
        {
            BuildUsageRow("req-day-1", "2026-01-01", "2026-01-01 08:00:00"),
            BuildUsageRow("req-day-2", "2026-01-02", "2026-01-02 09:30:00"),
            BuildUsageRow("req-day-3", "2026-01-03", "2026-01-03 21:15:00")
        };
        string path = WriteExportFile(document);

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        _import.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = manifest
                    .Providers.Select(p => new ApplyProviderRequest
                    {
                        TempId = p.TempId,
                        ApiKey = "sk-new-key-0005",
                        ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                    })
                    .ToList()
            }
        );

        var rows = _usage.ExportAllUsageRows();
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, r => r.RequestDate == "2026-01-01");
        Assert.Contains(rows, r => r.RequestDate == "2026-01-02");
        Assert.Contains(rows, r => r.RequestDate == "2026-01-03");

        var trend = _usage.GetTrend(
            new UsageFilter
            {
                Preset = "custom",
                StartDate = "2026-01-01",
                EndDate = "2026-01-03"
            },
            "total"
        );
        Assert.Equal(3, trend.Dates.Count);
        Assert.Equal(3, trend.Totals.Count(t => t > 0));
    }

    [Fact]
    public void ApplyImport_WithInvalidUsageDate_ShouldFallbackToNow()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        var document = BuildExportDocument();
        document.Usage = new List<UsageExportRow>
        {
            BuildUsageRow("req-bad-date", "not-a-date", "garbage")
        };
        string path = WriteExportFile(document);

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        _import.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = manifest
                    .Providers.Select(p => new ApplyProviderRequest
                    {
                        TempId = p.TempId,
                        ApiKey = "sk-new-key-0006",
                        ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                    })
                    .ToList()
            }
        );

        var row = Assert.Single(_usage.ExportAllUsageRows());
        Assert.Equal(DateTime.Now.ToString("yyyy-MM-dd"), row.RequestDate);
    }

    [Fact]
    public void ApplyImport_WithUnimportedProviderUsage_ShouldReportSkipped()
    {
        // 导出含两个 Provider，仅导入其一：另一 Provider 的用量行应被跳过并可回传计数。
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        var document = BuildExportDocument();
        document.Providers.Add(
            new ProviderExportItem
            {
                Name = "未导入服务商",
                Enabled = true,
                BaseUrl = "https://skip.example.com/v1",
                ProviderId = "export-p2",
                Models = new List<ModelConfig>
                {
                    new() { Id = "skip-model", DisplayName = "skip" }
                }
            }
        );
        document.Usage = new List<UsageExportRow>
        {
            BuildUsageRow("req-keep", "2026-02-01", "2026-02-01 10:00:00"),
            new()
            {
                ProviderId = "export-p2",
                ProviderName = "未导入服务商",
                ProviderBaseUrl = "https://skip.example.com/v1",
                ModelId = "skip-model",
                RequestId = "req-skip",
                RequestDate = "2026-02-02",
                RequestDatetime = "2026-02-02 11:00:00",
                InputTokens = 5,
                OutputTokens = 5
            }
        };
        string path = WriteExportFile(document);

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var keepProvider = manifest.Providers.First(p => p.BaseUrl == "https://api.openai.com/v1");
        ProvidersConfigDocument saved = _import.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = new List<ApplyProviderRequest>
                {
                    new()
                    {
                        TempId = keepProvider.TempId,
                        ApiKey = "sk-new-key-0007",
                        ImportedModelIds = keepProvider.Models.Select(m => m.Id).ToList()
                    }
                }
            },
            out int skipped
        );

        Assert.Equal(1, skipped);
        var rows = _usage.ExportAllUsageRows();
        Assert.Single(rows);
        Assert.Equal("req-keep", rows[0].RequestId);
        Assert.Single(saved.Providers);
    }

    private static UsageExportRow BuildUsageRow(string requestId, string date, string datetime) =>
        new()
        {
            ProviderId = "export-p1",
            ProviderName = "导入后别名",
            ProviderBaseUrl = "https://api.openai.com/v1",
            ModelId = "gpt-4o",
            RequestId = requestId,
            RequestDate = date,
            RequestTime = datetime.Length >= 19 ? datetime.Substring(11) : string.Empty,
            RequestDatetime = datetime,
            CreatedUtc = DateTime.UtcNow.ToString("o"),
            InputTokens = 100,
            OutputTokens = 20
        };

    [Fact]
    public void ApplyImport_ShouldMergeUsageOnceWithoutDuplication()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        var document = BuildExportDocument();
        document.Usage = new List<UsageExportRow>
        {
            new()
            {
                ProviderId = "export-p1",
                ProviderName = "导入后别名",
                ModelId = "gpt-4o",
                RequestId = "req-import-1",
                InputTokens = 100,
                OutputTokens = 20
            },
            new()
            {
                ProviderId = "export-p1",
                ProviderName = "导入后别名",
                ModelId = "gpt-4o",
                RequestId = "req-import-2",
                InputTokens = 200,
                OutputTokens = 30
            }
        };
        string path = WriteExportFile(document);

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        ApplyImportRequest BuildRequest() =>
            new()
            {
                ManifestToken = manifest.ManifestToken,
                Providers = manifest
                    .Providers.Select(p => new ApplyProviderRequest
                    {
                        TempId = p.TempId,
                        ApiKey = "sk-new-key-0004",
                        ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                    })
                    .ToList()
            };

        _import.ApplyAsync(BuildRequest());
        // 令牌一次性消费：重新解密同一文件后再导入，验证 request_id 去重不翻倍。
        ImportManifest second = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var secondRequest = BuildRequest();
        secondRequest.ManifestToken = second.ManifestToken;
        secondRequest.Providers = second
            .Providers.Select(p => new ApplyProviderRequest
            {
                TempId = p.TempId,
                ApiKey = "sk-new-key-0004",
                ImportedModelIds = p.Models.Select(m => m.Id).ToList()
            })
            .ToList();
        _import.ApplyAsync(secondRequest);

        int rows = _usage.ExportAllUsageRows().Count;
        Assert.Equal(2, rows);
    }

    [Fact]
    public void ApplyImport_WithExpiredToken_ShouldThrowTokenExpired()
    {
        string path = WriteExportFile(BuildExportDocument());
        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        var request = new ApplyImportRequest
        {
            ManifestToken = "not-a-real-token",
            Providers = new List<ApplyProviderRequest>()
        };

        var ex = Assert.Throws<ImportManifestException>(() => _import.ApplyAsync(request));
        Assert.Equal(ProviderImportService.CodeTokenExpired, ex.Code);
    }

    [Fact]
    public void PersistedProvidersJson_ShouldStoreEncryptedApiKey()
    {
        SeedLocalProvider(localId: "local-1", baseUrl: "https://api.openai.com/v1");
        string path = WriteExportFile(BuildExportDocument());

        ImportManifest manifest = _import.DecodeAsync(path, "pwd").GetAwaiter().GetResult();
        _import.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = manifest
                    .Providers.Select(p => new ApplyProviderRequest
                    {
                        TempId = p.TempId,
                        ApiKey = "sk-plaintext-should-not-persist-9999",
                        ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                    })
                    .ToList()
            }
        );

        string raw = File.ReadAllText(_providerConfig.ProvidersConfigFilePath);
        Assert.DoesNotContain("sk-plaintext-should-not-persist-9999", raw);
        Assert.Contains("apiKeyEncrypted", raw);
    }

    private static ProviderExportDocument BuildExportDocument() =>
        new()
        {
            SchemaVersion = 1,
            ExportedAtUtc = DateTime.UtcNow.ToString("O"),
            SourceMachine = "MACHINE-A",
            Providers = new List<ProviderExportItem>
            {
                new()
                {
                    Name = "导入后别名",
                    Enabled = true,
                    BaseUrl = "https://api.openai.com/v1",
                    ProxyMode = ProviderProxyMode.None,
                    Models = new List<ModelConfig>
                    {
                        new() { Id = "gpt-4o", DisplayName = "GPT-4o" },
                        new() { Id = "o3-mini", DisplayName = "o3-mini" }
                    }
                }
            }
        };

    private string WriteExportFile(ProviderExportDocument document)
    {
        string json = JsonSerializer.Serialize(document, ProviderExportJsonOptions.Options);
        string content = ExportEnvelopeCodec.Encode(json, "pwd");
        string path = Path.Combine(_tempRoot, $"export-{Guid.NewGuid():N}.haloexport");
        File.WriteAllText(path, content);
        return path;
    }

    private void SeedLocalProvider(string localId, string baseUrl)
    {
        _providerConfig.SaveProvidersConfig(
            new ProvidersConfigDocument
            {
                ActiveProviderId = localId,
                ActiveModelId = "gpt-4o",
                Providers = new List<ProviderConfig>
                {
                    new()
                    {
                        Id = localId,
                        Name = "本地服务商",
                        Enabled = true,
                        BaseUrl = baseUrl,
                        ApiKey = "sk-local-existing-1234",
                        Models = new List<ModelConfig>
                        {
                            new() { Id = "gpt-4o", DisplayName = "本地 GPT-4o" }
                        }
                    }
                }
            }
        );
    }
}
