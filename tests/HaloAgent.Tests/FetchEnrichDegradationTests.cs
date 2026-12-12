using System.Net;
using System.Text;
using HaloAgent.Core.Models;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Config;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.ModelCatalog;
using Host.Desktop.ModelCatalog.ModelsDev;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// P1 辅路降级单测：辅路抛异常时主路仍返回裸 id 且 EnrichedCount=0；开关关闭即退回纯主路。
/// 主路走本地 HttpListener 回环（不触公网）；辅路用 ThrowingClient 模拟断网。
/// </summary>
public sealed class FetchEnrichDegradationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapFile;

    public FetchEnrichDegradationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloEnrichDegrade_{Guid.NewGuid():N}");
        _bootstrapFile = Path.Combine(
            Path.GetTempPath(),
            $"HaloEnrichDegradeBootstrap_{Guid.NewGuid():N}.json"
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
            // 忽略临时目录清理竞态。
        }
    }

    private sealed class ThrowingClient : ModelsDevClient
    {
        public ThrowingClient()
            : base(new HaloHttpClientFactory()) { }

        public override Task<FetchResult> GetAsync(
            ProviderConfig? provider,
            string? etag,
            CancellationToken ct = default
        )
        {
            throw new HttpRequestException("simulated offline");
        }
    }

    private sealed class FixedSnapshotClient : ModelsDevClient
    {
        private readonly string _body;

        public FixedSnapshotClient(string body)
            : base(new HaloHttpClientFactory())
        {
            _body = body;
        }

        public override Task<FetchResult> GetAsync(
            ProviderConfig? provider,
            string? etag,
            CancellationToken ct = default
        )
        {
            return Task.FromResult(new FetchResult(_body, "\"etag-test\"", false));
        }
    }

    private (ProviderModelCatalogService service, string providerId) NewServiceWithLoopback(
        ModelsDevClient? modelsDevClient,
        string modelsBody
    )
    {
        // 本地回环主路：HttpListener 模拟 /models。
        var listener = new HttpListener();
        string prefix = $"http://127.0.0.1:{GetFreePort()}/upstream/";
        listener.Prefixes.Add(prefix);
        listener.Start();
        Task.Run(async () =>
        {
            try
            {
                while (listener.IsListening)
                {
                    var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    byte[] bytes = Encoding.UTF8.GetBytes(modelsBody);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx
                        .Response.OutputStream.WriteAsync(bytes, 0, bytes.Length)
                        .ConfigureAwait(false);
                    ctx.Response.Close();
                }
            }
            catch
            {
                // listener 关闭时退出。
            }
        });

        Disposables.Add(listener);

        var storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
        var proxyHub = new HaloHttpClientFactory();
        var providerConfigService = new ProviderConfigService(storage, proxyHub);
        var ignoreStore = new ModelCatalogIgnoreStore(storage);
        ModelsDevCache? cache =
            modelsDevClient == null ? null : new ModelsDevCache(storage, modelsDevClient);
        var service = new ProviderModelCatalogService(
            providerConfigService,
            proxyHub,
            ignoreStore,
            cache
        );

        var saved = providerConfigService.UpsertProvider(
            new ProviderConfig
            {
                Id = "provider-loopback",
                Name = "Loopback",
                BaseUrl = prefix.TrimEnd('/'),
                ProxyMode = ProviderProxyMode.None,
                Models = new List<ModelConfig>()
            }
        );
        string providerId = saved.Providers.First(p => p.Name == "Loopback").Id;
        return (service, providerId);
    }

    private static readonly List<HttpListener> Disposables = new();

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public void Ctor_NullCache_ShouldNotThrow()
    {
        var storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
        var proxyHub = new HaloHttpClientFactory();
        var providerConfigService = new ProviderConfigService(storage, proxyHub);
        var ignoreStore = new ModelCatalogIgnoreStore(storage);

        // 旧三参构造兼容：第四参可选，null 即纯主路。
        var service = new ProviderModelCatalogService(
            providerConfigService,
            proxyHub,
            ignoreStore,
            null
        );
        Assert.NotNull(service);
    }

    [Fact]
    public async Task Fetch_EnrichThrows_ShouldReturnBareIdsWithZeroEnriched()
    {
        var (service, providerId) = NewServiceWithLoopback(
            new ThrowingClient(),
            "{\"data\": [{\"id\": \"loop-model-a\"}, {\"id\": \"loop-model-b\"}]}"
        );

        var result = await service.FetchAsync(providerId);

        Assert.Equal(2, result.Models.Count);
        Assert.Equal(0, result.EnrichedCount);
        Assert.True(result.EnrichElapsedMs >= 0);
        Assert.False(result.ModelsDevStale);
        Assert.All(result.Models, m => Assert.Equal("none", m.MatchConfidence));
    }

    [Fact]
    public async Task Fetch_NullCache_ShouldReturnBareIdsWithZeroEnriched()
    {
        var (service, providerId) = NewServiceWithLoopback(
            null,
            "{\"data\": [{\"id\": \"loop-model-a\"}]}"
        );

        var result = await service.FetchAsync(providerId);

        Assert.Single(result.Models);
        Assert.Equal(0, result.EnrichedCount);
        Assert.All(result.Models, m => Assert.Equal("none", m.MatchConfidence));
    }

    [Fact]
    public async Task Fetch_EnrichSuccess_ShouldFillSuggestionsAndCount()
    {
        string snapshotBody =
            "{\"loopprovider\": {\"api\": \"http://127.0.0.1:9/upstream\", \"name\": \"Loopback\", \"id\": \"loopprovider\", \"models\": {\"loop-model-a\": {\"id\": \"loop-model-a\", \"name\": \"Loop A\", \"limit\": {\"context\": 200000, \"output\": 8000}, \"modalities\": {\"input\": [\"text\", \"image\"]}, \"temperature\": false}}}}";
        var (service, providerId) = NewServiceWithLoopback(
            new FixedSnapshotClient(snapshotBody),
            "{\"data\": [{\"id\": \"loop-model-a\"}, {\"id\": \"loop-model-unknown\"}]}"
        );

        var result = await service.FetchAsync(providerId);

        Assert.Equal(2, result.Models.Count);
        // L1 host 不等（快照 api 为占位），但 L2 Name 模糊（Loopback）命中 → suffix。
        var hit = result.Models.First(m => m.Id == "loop-model-a");
        Assert.Equal("exact", hit.MatchConfidence);
        Assert.Equal(200000, hit.SuggestedContextTokens);
        Assert.Equal(true, hit.SuggestedVision);
        Assert.Equal(true, hit.SuggestedTemperatureNull);
        Assert.Equal(1, result.EnrichedCount);
        var miss = result.Models.First(m => m.Id == "loop-model-unknown");
        Assert.Equal("none", miss.MatchConfidence);
    }
}
