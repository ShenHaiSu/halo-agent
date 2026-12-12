using System.Text.Json;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Plugins;

/// <summary>插件注册项（磁盘持久化形状）：用户意图 = 装了什么 / 是否启用 / 凭据密文。</summary>
public sealed class PluginInstallEntry
{
    public string Id { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string AddedAtUtc { get; set; } = string.Empty;
    public Dictionary<string, PluginSecretField> Secrets { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>凭据三态：Encrypted 落盘；Masked/HasValue 下发前端，明文/密文绝不进前端 DTO。</summary>
public sealed class PluginSecretField
{
    public string Encrypted { get; set; } = string.Empty;
    public string Masked { get; set; } = string.Empty;
    public bool HasValue { get; set; }
}

/// <summary>installed.json 根文档；version 预留结构升级。</summary>
public sealed class PluginRegistryDocument
{
    public int Version { get; set; } = 1;
    public List<PluginInstallEntry> Entries { get; set; } = new();
}

/// <summary>文件系统窄接口（只暴露插件存储所需能力，测试给内存替身）。</summary>
public interface IPluginFileStore
{
    bool FileExists(string path);
    string? ReadAllText(string path);
    void WriteAllTextAtomic(string path, string content);
}

/// <summary>生产文件存储实现（原子写，防断电损坏）。</summary>
public sealed class PluginFileStore : IPluginFileStore
{
    public bool FileExists(string path) => File.Exists(path);

    public string? ReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    public void WriteAllTextAtomic(string path, string content) =>
        AtomicFileWriter.WriteJsonAtomic(path, JsonDocument.Parse(content).RootElement.Clone());
}

/// <summary>插件注册表窄接口（依赖倒置，测试给内存替身）。</summary>
public interface IPluginStore
{
    string RegistryPath { get; }
    PluginInstallEntry? Get(string id);
    IReadOnlyList<PluginInstallEntry> List();
    bool Contains(string id);
    PluginInstallEntry Upsert(string id, bool enabled);
    bool SetEnabled(string id, bool enabled);
    bool Remove(string id);
    void SetSecret(string id, string key, string? plain);
    string GetSecretPlain(string id, string key);
    IReadOnlyList<PluginSecretViewDto> GetSecretViews(string id);
}

/// <summary>
/// 插件注册表持久化（唯一出口）：installed.json 读写 + 三态凭据 + 原子写。
/// 不判断启用逻辑（交 PluginLoader）；凭据加解密复用 SecretProtector。
/// </summary>
public sealed class PluginStore : IPluginStore
{
    private readonly IPluginFileStore _files;
    private readonly object _sync = new();
    private PluginRegistryDocument _cache;
    private bool _loaded;

    public PluginStore(string registryPath, IPluginFileStore? files = null)
    {
        RegistryPath = registryPath ?? string.Empty;
        _files = files ?? new PluginFileStore();
        _cache = new PluginRegistryDocument();
    }

    public string RegistryPath { get; }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        var doc = LoadDocument();
        _cache = doc ?? new PluginRegistryDocument();
    }

    private PluginRegistryDocument? LoadDocument()
    {
        try
        {
            var json = _files.ReadAllText(RegistryPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            var doc = JsonSerializer.Deserialize<PluginRegistryDocument>(
                json,
                HaloJsonOptions.IndentedCamelCase
            );
            if (doc?.Entries == null)
            {
                return null;
            }
            // 清洗：忽略 id 为空的坏项，补齐凭据字典。
            doc.Entries = doc.Entries.Where(e => !string.IsNullOrWhiteSpace(e.Id)).ToList();
            foreach (var e in doc.Entries)
            {
                e.Secrets ??= new Dictionary<string, PluginSecretField>(
                    StringComparer.OrdinalIgnoreCase
                );
            }
            return doc;
        }
        catch
        {
            return null;
        }
    }

    public PluginInstallEntry? Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        lock (_sync)
        {
            EnsureLoaded();
            return _cache.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)
            );
        }
    }

    public IReadOnlyList<PluginInstallEntry> List()
    {
        lock (_sync)
        {
            EnsureLoaded();
            return _cache.Entries.ToList();
        }
    }

    public bool Contains(string id) => Get(id) != null;

    /// <summary>新增或更新条目（不触碰 Secrets，凭据走单独方法）。</summary>
    public PluginInstallEntry Upsert(string id, bool enabled)
    {
        lock (_sync)
        {
            EnsureLoaded();
            var entry = _cache.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (entry == null)
            {
                entry = new PluginInstallEntry
                {
                    Id = id,
                    AddedAtUtc = DateTime.UtcNow.ToString("O"),
                };
                _cache.Entries.Add(entry);
            }
            entry.Enabled = enabled;
            Flush();
            return entry;
        }
    }

    /// <summary>设置启用位（不存在则创建），返回是否发生变化。</summary>
    public bool SetEnabled(string id, bool enabled)
    {
        lock (_sync)
        {
            EnsureLoaded();
            var entry = _cache.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (entry == null)
            {
                _cache.Entries.Add(
                    new PluginInstallEntry
                    {
                        Id = id,
                        Enabled = enabled,
                        AddedAtUtc = DateTime.UtcNow.ToString("O"),
                    }
                );
                Flush();
                return true;
            }
            if (entry.Enabled == enabled)
            {
                return false;
            }
            entry.Enabled = enabled;
            Flush();
            return true;
        }
    }

    public bool Remove(string id)
    {
        lock (_sync)
        {
            EnsureLoaded();
            int n = _cache.Entries.RemoveAll(e =>
                string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (n > 0)
            {
                Flush();
            }
            return n > 0;
        }
    }

    /// <summary>
    /// 写入凭据：明文经 DPAPI 加密落盘，前端只见掩码 + hasValue。plain 为空/空白 = 清空该凭据。
    /// </summary>
    public void SetSecret(string id, string key, string? plain)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }
        lock (_sync)
        {
            EnsureLoaded();
            var entry = _cache.Entries.FirstOrDefault(e =>
                string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (entry == null)
            {
                entry = new PluginInstallEntry
                {
                    Id = id,
                    AddedAtUtc = DateTime.UtcNow.ToString("O"),
                };
                _cache.Entries.Add(entry);
            }
            if (string.IsNullOrEmpty(plain))
            {
                entry.Secrets.Remove(key);
            }
            else
            {
                entry.Secrets[key] = new PluginSecretField
                {
                    Encrypted = SecretProtector.Protect(plain),
                    Masked = SecretProtector.MaskSecret(plain),
                    HasValue = true,
                };
            }
            Flush();
        }
    }

    /// <summary>取凭据明文（仅注入瞬间在内存使用；跨机器解密失败返回空串）。</summary>
    public string GetSecretPlain(string id, string key)
    {
        var field = Get(id)?.Secrets.GetValueOrDefault(key);
        return field == null || !field.HasValue
            ? string.Empty
            : SecretProtector.Unprotect(field.Encrypted);
    }

    /// <summary>凭据的掩码视图（供前端 DTO，无明文/密文）。</summary>
    public IReadOnlyList<PluginSecretViewDto> GetSecretViews(string id)
    {
        var entry = Get(id);
        if (entry == null)
        {
            return Array.Empty<PluginSecretViewDto>();
        }
        return entry
            .Secrets.Select(kv => new PluginSecretViewDto(
                kv.Key,
                kv.Value.Masked,
                kv.Value.HasValue
            ))
            .OrderBy(d => d.Key, StringComparer.Ordinal)
            .ToList();
    }

    private void Flush()
    {
        _cache.Version = 1;
        var json = JsonSerializer.Serialize(_cache, HaloJsonOptions.IndentedCamelCase);
        _files.WriteAllTextAtomic(RegistryPath, json);
    }
}

/// <summary>前端凭据视图（密钥 / 掩码 / 是否有值，绝不含明文或密文）。</summary>
public sealed record PluginSecretViewDto(string Key, string Masked, bool HasValue);
