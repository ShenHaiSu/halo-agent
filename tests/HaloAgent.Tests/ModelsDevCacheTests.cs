using System.Net;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.ModelCatalog.ModelsDev;
using Xunit;

namespace HaloAgent.Tests;

/// <summary>
/// P1 ModelsDevCache 单测：TTL/ETag-304/损坏文件降级（FakeClient 注入，不触公网）。
/// </summary>
public sealed class ModelsDevCacheTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _bootstrapFile;
    private readonly StoragePathManager _storage;

    public ModelsDevCacheTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"HaloModelsDev_{Guid.NewGuid():N}");
        _bootstrapFile = Path.Combine(
            Path.GetTempPath(),
            $"HaloModelsDevBootstrap_{Guid.NewGuid():N}.json"
        );
        Directory.CreateDirectory(_tempRoot);
        _storage = StoragePathManager.Initialize(
            _bootstrapFile,
            Path.Combine(_tempRoot, "HaloAgentData"),
            Path.Combine(_tempRoot, "HaloAgentDataFallback")
        );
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

    private sealed class FakeClient : ModelsDevClient
    {
        private readonly Func<string?, CancellationToken, Task<FetchResult>> _handler;

        public FakeClient(Func<string?, CancellationToken, Task<FetchResult>> handler)
            : base(new HaloHttpClientFactory())
        {
            _handler = handler;
        }

        public int Calls { get; private set; }

        public string? LastEtag { get; private set; }

        public override Task<FetchResult> GetAsync(
            ProviderConfig? provider,
            string? etag,
            CancellationToken ct = default
        )
        {
            Calls++;
            LastEtag = etag;
            return _handler(etag, ct);
        }
    }

    private static string SampleBody()
    {
        return "{\"openai\": {\"api\": \"https://api.openai.com/v1\", \"name\": \"OpenAI\", \"id\": \"openai\", \"models\": {\"gpt-5\": {\"id\": \"gpt-5\", \"name\": \"GPT 5\", \"limit\": {\"context\": 400000, \"output\": 128000}, \"modalities\": {\"input\": [\"text\"]}}}}}";
    }

    [Fact]
    public async Task GetSnapshot_FileFresh_ShouldNotHitNetwork()
    {
        var fake = new FakeClient(
            (_, _) =>
                Task.FromResult(new ModelsDevClient.FetchResult(SampleBody(), "\"etag-1\"", false))
        );
        var cache = new ModelsDevCache(_storage, fake);

        var first = await cache.GetSnapshotAsync(null);
        Assert.False(first.Stale);
        Assert.Equal(1, fake.Calls);

        var second = await cache.GetSnapshotAsync(null);
        Assert.False(second.Stale);
        // 内存 TTL 内：第二次零公网请求。
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task GetSnapshot_Etag304_ShouldRenewWithoutBody()
    {
        var fake = new FakeClient(
            (etag, _) =>
            {
                Assert.Equal("\"etag-1\"", etag);
                return Task.FromResult(
                    new ModelsDevClient.FetchResult(string.Empty, "\"etag-1\"", notModified: true)
                );
            }
        );
        var cache = new ModelsDevCache(_storage, fake);

        // 预置旧文件（TTL 过期）+ etag，迫使走条件请求。
        Directory.CreateDirectory(cache.CacheDirectory);
        await File.WriteAllTextAsync(cache.ApiJsonPath, SampleBody());
        await File.WriteAllTextAsync(cache.EtagPath, "\"etag-1\"");
        File.SetLastWriteTimeUtc(cache.ApiJsonPath, DateTime.UtcNow - TimeSpan.FromHours(25));

        var result = await cache.GetSnapshotAsync(null);
        Assert.False(result.Stale);
        Assert.False(result.Snapshot.IsEmpty);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task GetSnapshot_CorruptFile_ShouldRefetch()
    {
        var fake = new FakeClient(
            (_, _) =>
                Task.FromResult(new ModelsDevClient.FetchResult(SampleBody(), "\"etag-2\"", false))
        );
        var cache = new ModelsDevCache(_storage, fake);

        Directory.CreateDirectory(cache.CacheDirectory);
        await File.WriteAllTextAsync(cache.ApiJsonPath, "{not-json");

        var result = await cache.GetSnapshotAsync(null);
        Assert.False(result.Snapshot.IsEmpty);
        Assert.Equal(1, fake.Calls);
        // 损坏文件已被重建为合法 JSON。
        string rebuilt = await File.ReadAllTextAsync(cache.ApiJsonPath);
        Assert.Contains("gpt-5", rebuilt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSnapshot_NetworkDownWithStaleFile_ShouldReturnStale()
    {
        var fake = new FakeClient(
            (_, _) =>
                Task.FromException<ModelsDevClient.FetchResult>(new HttpRequestException("down"))
        );
        var cache = new ModelsDevCache(_storage, fake);

        Directory.CreateDirectory(cache.CacheDirectory);
        await File.WriteAllTextAsync(cache.ApiJsonPath, SampleBody());
        File.SetLastWriteTimeUtc(cache.ApiJsonPath, DateTime.UtcNow - TimeSpan.FromHours(25));

        var result = await cache.GetSnapshotAsync(null);
        Assert.True(result.Stale);
        Assert.False(result.Snapshot.IsEmpty);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task GetSnapshot_NetworkDownWithoutFile_ShouldThrowUnavailable()
    {
        var fake = new FakeClient(
            (_, _) =>
                Task.FromException<ModelsDevClient.FetchResult>(new HttpRequestException("down"))
        );
        var cache = new ModelsDevCache(_storage, fake);

        await Assert.ThrowsAsync<ModelsDevUnavailableException>(() => cache.GetSnapshotAsync(null));
    }
}
