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
/// 端到端迁移：A 机导出 → B 机导入，验证业务字段一致、密钥为 B 机新填、
/// 用量按 baseUrl 归属到 B 机本地 Provider 且不重复、导出文件无明文 key。
/// </summary>
public sealed class ProviderTransferEndToEndTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapA;
    private readonly string _bootstrapB;
    private readonly StoragePathManager _storageA;
    private readonly StoragePathManager _storageB;
    private readonly ProviderConfigService _configA;
    private readonly ProviderConfigService _configB;
    private readonly UsageMetricsService _usageA;
    private readonly UsageMetricsService _usageB;
    private readonly ProviderExportService _exportA;
    private readonly ProviderImportService _importB;

    public ProviderTransferEndToEndTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloE2E_{Guid.NewGuid():N}");
        _bootstrapA = Path.Combine(_tempRoot, "bootstrap-a.json");
        _bootstrapB = Path.Combine(_tempRoot, "bootstrap-b.json");
        Directory.CreateDirectory(_tempRoot);

        _storageA = StoragePathManager.Initialize(
            _bootstrapA,
            Path.Combine(_tempRoot, "MachineA"),
            Path.Combine(_tempRoot, "MachineA")
        );
        _storageB = StoragePathManager.Initialize(
            _bootstrapB,
            Path.Combine(_tempRoot, "MachineB"),
            Path.Combine(_tempRoot, "MachineB")
        );
        _configA = new ProviderConfigService(_storageA, new HaloHttpClientFactory());
        _configB = new ProviderConfigService(_storageB, new HaloHttpClientFactory());
        _usageA = new UsageMetricsService(_storageA);
        _usageB = new UsageMetricsService(_storageB);
        _exportA = new ProviderExportService(_configA, _usageA, _storageA);
        _importB = new ProviderImportService(_configB, _usageB);
    }

    public void Dispose()
    {
        _usageA.Dispose();
        _usageB.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // 忽略临时目录清理竞态
        }
    }

    [Fact]
    public async Task ExportOnMachineA_ImportOnMachineB_ShouldMigrateWithoutSecrets()
    {
        const string apiKeyA = "sk-machine-a-secret-key-abcdef123456";
        const string proxyPasswordA = "machine-a-proxy-password";
        SeedMachineA(apiKeyA, proxyPasswordA);
        _usageA.EnqueueFlush(
            new List<PendingUsageRow>
            {
                new()
                {
                    ProviderId = "pa",
                    ProviderName = "迁移服务商",
                    ModelId = "gpt-4o",
                    Input = 120,
                    Output = 30,
                    Cached = 12,
                    RequestId = "req-e2e-1"
                }
            },
            "sess-e2e",
            "ws-e2e"
        );
        WaitForUsage(_usageA, 1);

        string exportPath = await _exportA.ExportAsync("e2e-passphrase");
        string fileContent = await File.ReadAllTextAsync(exportPath);
        Assert.DoesNotContain("sk-", fileContent, StringComparison.Ordinal);
        Assert.DoesNotContain(apiKeyA, fileContent, StringComparison.Ordinal);
        Assert.DoesNotContain(proxyPasswordA, fileContent, StringComparison.Ordinal);

        ImportManifest manifest = await _importB.DecodeAsync(exportPath, "e2e-passphrase");
        var providerManifest = Assert.Single(manifest.Providers);
        Assert.Equal("迁移服务商", providerManifest.Name);
        Assert.Equal("https://api.migrated.example.com/v1", providerManifest.BaseUrl);
        Assert.Equal(2, providerManifest.Models.Count);

        ProvidersConfigDocument saved = _importB.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = new List<ApplyProviderRequest>
                {
                    new()
                    {
                        TempId = providerManifest.TempId,
                        ApiKey = "sk-machine-b-new-key-9876543210",
                        ImportedModelIds = providerManifest.Models.Select(m => m.Id).ToList()
                    }
                }
            }
        );

        // B 机初始自带默认服务商，导入后按 baseUrl 命中新建，故按 baseUrl 定位。
        var provider = saved.Providers.First(p =>
            p.BaseUrl == "https://api.migrated.example.com/v1"
        );
        Assert.Equal("迁移服务商", provider.Name);
        Assert.Equal(ProviderProxyMode.Custom, provider.ProxyMode);
        Assert.Equal("proxy.migrated.example.com", provider.CustomProxy!.Host);
        Assert.Equal(2, provider.Models.Count);

        // B 机落盘密文可解出 B 机新填的 key，且不是 A 机 key。
        string persistedKey = _configB.GetDecryptedApiKey(provider);
        Assert.Equal("sk-machine-b-new-key-9876543210", persistedKey);
        Assert.NotEqual(apiKeyA, persistedKey);
        string rawJson = await File.ReadAllTextAsync(_configB.ProvidersConfigFilePath);
        Assert.DoesNotContain("sk-machine-b-new-key-9876543210", rawJson);
        Assert.DoesNotContain(apiKeyA, rawJson);

        // 用量归属到 B 机本地 Provider，且不串号。
        var usageRows = _usageB.ExportAllUsageRows();
        var row = Assert.Single(usageRows);
        Assert.Equal(provider.Id, row.ProviderId);
        Assert.Equal("迁移服务商", row.ProviderName);
        Assert.Equal(120, row.InputTokens);
    }

    [Fact]
    public async Task ImportSameFileTwice_ShouldNotDuplicateUsage()
    {
        const string apiKeyA = "sk-machine-a-secret-key-abcdef123456";
        SeedMachineA(apiKeyA, string.Empty);
        _usageA.EnqueueFlush(
            new List<PendingUsageRow>
            {
                new()
                {
                    ProviderId = "pa",
                    ProviderName = "迁移服务商",
                    ModelId = "gpt-4o",
                    Input = 10,
                    Output = 5,
                    RequestId = "req-e2e-dup"
                }
            },
            "sess-e2e",
            "ws-e2e"
        );
        WaitForUsage(_usageA, 1);

        string exportPath = await _exportA.ExportAsync("e2e-passphrase");
        await ImportOnceAsync(exportPath);
        await ImportOnceAsync(exportPath);

        Assert.Single(_usageB.ExportAllUsageRows());
    }

    private async Task ImportOnceAsync(string exportPath)
    {
        ImportManifest manifest = await _importB.DecodeAsync(exportPath, "e2e-passphrase");
        _importB.ApplyAsync(
            new ApplyImportRequest
            {
                ManifestToken = manifest.ManifestToken,
                Providers = manifest
                    .Providers.Select(p => new ApplyProviderRequest
                    {
                        TempId = p.TempId,
                        ApiKey = "sk-machine-b-new-key-9876543210",
                        ImportedModelIds = p.Models.Select(m => m.Id).ToList()
                    })
                    .ToList()
            }
        );
    }

    private void WaitForUsage(UsageMetricsService usage, int expected)
    {
        for (int i = 0; i < 50; i++)
        {
            if (usage.ExportAllUsageRows().Count >= expected)
            {
                return;
            }

            System.Threading.Thread.Sleep(50);
        }
    }

    private void SeedMachineA(string apiKey, string proxyPassword)
    {
        _configA.SaveProvidersConfig(
            new ProvidersConfigDocument
            {
                ActiveProviderId = "pa",
                ActiveModelId = "gpt-4o",
                Providers = new List<ProviderConfig>
                {
                    new()
                    {
                        Id = "pa",
                        Name = "迁移服务商",
                        Enabled = true,
                        BaseUrl = "https://api.migrated.example.com/v1",
                        ApiKey = apiKey,
                        ProxyMode = ProviderProxyMode.Custom,
                        CustomProxy = new ManualProxyConfig
                        {
                            Scheme = "http",
                            Host = "proxy.migrated.example.com",
                            Port = 3128,
                            RequiresAuth = true,
                            Username = "migrated-user",
                            Password = string.IsNullOrWhiteSpace(proxyPassword)
                                ? null
                                : proxyPassword
                        },
                        Models = new List<ModelConfig>
                        {
                            new() { Id = "gpt-4o", DisplayName = "GPT-4o" },
                            new() { Id = "o3-mini", DisplayName = "o3-mini" }
                        }
                    }
                }
            }
        );
    }
}
