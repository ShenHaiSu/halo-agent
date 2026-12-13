using System.Text.Json;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Network;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.ModelCatalog.ModelsDev;

/// <summary>
/// models.dev 快照缓存：落盘 cache/models-dev/v1-api.json + v1-api.etag（目录经 StoragePathManager 解析），TTL 24h。
/// GetAsync 语义：内存（TTL 内）→ 文件（TTL 内）→ 条件请求（If-None-Match，304 续期）→ 200 落盘重建索引；
/// 任何异常抛 ModelsDevUnavailableException（内部异常，不出桥）。
/// 损坏文件降级：JSON 坏则删文件按缺失处理；TTL 过期但有旧文件且公网失败时返回旧值并标 Stale=true。
/// </summary>
public sealed class ModelsDevCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    private readonly StoragePathManager _storage;
    private readonly ModelsDevClient _client;
    private readonly object _syncLock = new();
    private ModelsDevSnapshot? _memory;
    private DateTime _memoryAtUtc = DateTime.MinValue;
    private bool _memoryStale;

    public ModelsDevCache(StoragePathManager storage, HaloHttpClientFactory httpClientFactory)
        : this(
            storage,
            new ModelsDevClient(
                httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory))
            )
        ) { }

    public ModelsDevCache(StoragePathManager storage, ModelsDevClient client)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public string CacheDirectory => Path.Combine(_storage.CurrentDataRoot, "cache", "models-dev");

    public string ApiJsonPath => Path.Combine(CacheDirectory, "v1-api.json");

    public string EtagPath => Path.Combine(CacheDirectory, "v1-api.etag");

    public sealed class SnapshotResult
    {
        public SnapshotResult(ModelsDevSnapshot snapshot, bool stale)
        {
            Snapshot = snapshot;
            Stale = stale;
        }

        public ModelsDevSnapshot Snapshot { get; }

        public bool Stale { get; }
    }

    /// <summary>是否启用辅路（ModelsDev__Enabled=false 即退回纯主路）。默认 true。</summary>
    public static bool IsEnabled()
    {
        string? raw = Environment.GetEnvironmentVariable("ModelsDev__Enabled");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string v = raw.Trim().ToLowerInvariant();
        return v is not ("0" or "false" or "no" or "off" or "disabled");
    }

    public async Task<SnapshotResult> GetSnapshotAsync(
        ProviderConfig? provider,
        CancellationToken ct = default
    )
    {
        lock (_syncLock)
        {
            if (_memory != null && !_memory.IsEmpty && DateTime.UtcNow - _memoryAtUtc < Ttl)
            {
                return new SnapshotResult(_memory, _memoryStale);
            }
        }

        // 文件（TTL 内）→ 直接用。
        ModelsDevSnapshot? fileSnapshot = TryLoadFile(out DateTime fileAtUtc, out _);
        if (fileSnapshot != null && !fileSnapshot.IsEmpty && DateTime.UtcNow - fileAtUtc < Ttl)
        {
            lock (_syncLock)
            {
                _memory = fileSnapshot;
                _memoryAtUtc = fileAtUtc;
                _memoryStale = false;
            }

            return new SnapshotResult(fileSnapshot, stale: false);
        }

        string? etag = TryReadEtag();
        try
        {
            ModelsDevClient.FetchResult fetched = await _client
                .GetAsync(provider, etag, ct)
                .ConfigureAwait(false);

            if (fetched.NotModified)
            {
                // 304：旧文件续期（摸一下 mtime 实现续期）。
                TouchFile(ApiJsonPath);
                ModelsDevSnapshot? renewed = TryLoadFile(out DateTime renewedAt, out _);
                if (renewed != null && !renewed.IsEmpty)
                {
                    lock (_syncLock)
                    {
                        _memory = renewed;
                        _memoryAtUtc = DateTime.UtcNow;
                        _memoryStale = false;
                    }

                    return new SnapshotResult(renewed, stale: false);
                }

                throw new ModelsDevUnavailableException("models.dev 304 但本地缓存缺失");
            }

            ModelsDevSnapshot snapshot = ParseBody(fetched.Body);
            if (snapshot.IsEmpty)
            {
                throw new ModelsDevUnavailableException("models.dev 响应解析为空");
            }

            Persist(fetched.Body, fetched.Etag);
            lock (_syncLock)
            {
                _memory = snapshot;
                _memoryAtUtc = DateTime.UtcNow;
                _memoryStale = false;
            }

            return new SnapshotResult(snapshot, stale: false);
        }
        catch (ModelsDevUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new ModelsDevUnavailableException("models.dev 请求超时或取消", ex);
        }
        catch (Exception ex)
        {
            // 公网失败但有旧文件（TTL 过期）→ 返回旧值并标 Stale=true。
            if (fileSnapshot != null && !fileSnapshot.IsEmpty)
            {
                HaloLogger.App.Warn("[ModelCatalog][models.dev] 公网失败，返回过期缓存: " + ex.Message);
                lock (_syncLock)
                {
                    _memory = fileSnapshot;
                    _memoryAtUtc = fileAtUtc;
                    _memoryStale = true;
                }

                return new SnapshotResult(fileSnapshot, stale: true);
            }

            throw new ModelsDevUnavailableException("models.dev 不可用: " + ex.Message, ex);
        }
    }

    private ModelsDevSnapshot? TryLoadFile(out DateTime fileAtUtc, out string? etag)
    {
        fileAtUtc = DateTime.MinValue;
        etag = TryReadEtag();
        try
        {
            if (!File.Exists(ApiJsonPath))
            {
                return null;
            }

            fileAtUtc = File.GetLastWriteTimeUtc(ApiJsonPath);
            string json = File.ReadAllText(ApiJsonPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(json);
            ModelsDevSnapshot snapshot = ModelsDevMapper.BuildSnapshot(doc.RootElement);
            if (snapshot.IsEmpty)
            {
                // 空快照视为损坏。
                TryDeleteCorrupt();
                return null;
            }

            return snapshot;
        }
        catch (JsonException)
        {
            // 损坏文件降级：删文件按缺失处理。
            TryDeleteCorrupt();
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static ModelsDevSnapshot ParseBody(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return ModelsDevMapper.BuildSnapshot(doc.RootElement);
    }

    private void Persist(string body, string? etag)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllText(ApiJsonPath, body);
            if (!string.IsNullOrWhiteSpace(etag))
            {
                File.WriteAllText(EtagPath, etag.Trim());
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn("[ModelCatalog][models.dev] 缓存落盘失败: " + ex.Message);
        }
    }

    private string? TryReadEtag()
    {
        try
        {
            if (!File.Exists(EtagPath))
            {
                return null;
            }

            string etag = File.ReadAllText(EtagPath).Trim();
            return string.IsNullOrEmpty(etag) ? null : etag;
        }
        catch
        {
            return null;
        }
    }

    private void TryDeleteCorrupt()
    {
        try
        {
            if (File.Exists(ApiJsonPath))
            {
                File.Delete(ApiJsonPath);
            }
        }
        catch
        {
            // 忽略删除异常。
        }
    }

    private static void TouchFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
        }
        catch
        {
            // 忽略续期异常。
        }
    }
}
