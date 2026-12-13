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
/// 导出编排单测：密钥剥离、序列化不含密钥子串、导出→解码往返一致、默认目录落盘。
/// </summary>
public sealed class ProviderExportServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapFile;
    private readonly StoragePathManager _storage;
    private readonly ProviderConfigService _providerConfig;
    private readonly UsageMetricsService _usage;
    private readonly ProviderExportService _export;

    public ProviderExportServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloExport_{Guid.NewGuid():N}");
        _bootstrapFile = Path.Combine(
            Path.GetTempPath(),
            $"HaloExportBootstrap_{Guid.NewGuid():N}.json"
        );
        Directory.CreateDirectory(_tempRoot);
        _storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
        _providerConfig = new ProviderConfigService(_storage, new HaloHttpClientFactory());
        _usage = new UsageMetricsService(_storage);
        _export = new ProviderExportService(_providerConfig, _usage, _storage);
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
    public void SerializedDocument_ShouldNotContainSecretFieldNames()
    {
        SeedProvider();

        string json = JsonSerializer.Serialize(
            _export.BuildDocument(),
            ProviderExportJsonOptions.Options
        );

        Assert.DoesNotContain("apiKey", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("passwordEncrypted", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-proj-export-secret", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proxy-secret", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExportThenDecode_ShouldKeepBusinessFieldsAndDropSecrets()
    {
        SeedProvider();

        string plainJson = JsonSerializer.Serialize(
            _export.BuildDocument(),
            ProviderExportJsonOptions.Options
        );
        string fileContent = ExportEnvelopeCodec.Encode(plainJson, "passphrase");
        var document = JsonSerializer.Deserialize<ProviderExportDocument>(
            ExportEnvelopeCodec.Decode(fileContent, "passphrase"),
            ProviderExportJsonOptions.Options
        );

        Assert.NotNull(document);
        var item = Assert.Single(document!.Providers);
        Assert.Equal("OpenAI 兼容", item.Name);
        Assert.Equal("https://api.openai.com/v1", item.BaseUrl);
        Assert.True(item.Enabled);
        Assert.Equal(ProviderProxyMode.Custom, item.ProxyMode);
        Assert.NotNull(item.CustomProxy);
        Assert.Null(item.CustomProxy!.Password);
        Assert.Null(item.CustomProxy.PasswordEncrypted);
        Assert.Null(item.CustomProxy.PasswordMasked);
        Assert.Equal("proxy.example.com", item.CustomProxy.Host);
        Assert.Equal("proxy-user", item.CustomProxy.Username);
        Assert.Single(item.Models);
        Assert.Equal("gpt-4o", item.Models[0].Id);
        Assert.Single(item.CustomHeaders);
        Assert.Equal("X-Tenant", item.CustomHeaders[0].Key);
    }

    [Fact]
    public async Task ExportAsync_ShouldWriteEnvelopeFileUnderExportsDirectory()
    {
        SeedProvider();

        string path = await _export.ExportAsync("passphrase");

        Assert.StartsWith(_storage.ExportsDirectory, path, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".haloexport", path, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(path));

        string content = await File.ReadAllTextAsync(path);
        var document = JsonSerializer.Deserialize<ProviderExportDocument>(
            ExportEnvelopeCodec.Decode(content, "passphrase"),
            ProviderExportJsonOptions.Options
        );
        Assert.Single(document!.Providers);
        Assert.DoesNotContain("sk-", content, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportDocument_ShouldCarryUsageRowsSnapshot()
    {
        _usage.EnqueueFlush(
            new List<PendingUsageRow>
            {
                new()
                {
                    ProviderId = "p1",
                    ProviderName = "OpenAI 兼容",
                    ModelId = "gpt-4o",
                    Input = 100,
                    Output = 50,
                    Cached = 10,
                    RequestId = "req-export-1"
                }
            },
            "sess-1",
            "ws-1"
        );
        WaitForUsageRows(1);

        var document = _export.BuildDocument();

        var row = Assert.Single(document.Usage);
        Assert.Equal("req-export-1", row.RequestId);
        Assert.Equal(100, row.InputTokens);
        Assert.Equal(50, row.OutputTokens);
    }

    private void WaitForUsageRows(int expected)
    {
        for (int i = 0; i < 50; i++)
        {
            if (_usage.ExportAllUsageRows().Count >= expected)
            {
                return;
            }

            System.Threading.Thread.Sleep(50);
        }
    }

    private void SeedProvider()
    {
        _providerConfig.SaveProvidersConfig(
            new ProvidersConfigDocument
            {
                ActiveProviderId = "p1",
                ActiveModelId = "gpt-4o",
                Providers = new List<ProviderConfig>
                {
                    new()
                    {
                        Id = "p1",
                        Name = "OpenAI 兼容",
                        Enabled = true,
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = "sk-proj-export-secret-0123456789",
                        ProxyMode = ProviderProxyMode.Custom,
                        CustomProxy = new ManualProxyConfig
                        {
                            Scheme = "http",
                            Host = "proxy.example.com",
                            Port = 8080,
                            RequiresAuth = true,
                            Username = "proxy-user",
                            Password = "proxy-secret"
                        },
                        EnableCustomHeaders = true,
                        CustomHeaders = new List<CustomHeaderEntry>
                        {
                            new() { Key = "X-Tenant", ValueTemplate = "halo" }
                        },
                        Models = new List<ModelConfig>
                        {
                            new() { Id = "gpt-4o", DisplayName = "GPT-4o" }
                        }
                    }
                }
            }
        );
    }
}
