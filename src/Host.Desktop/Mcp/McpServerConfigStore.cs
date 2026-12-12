using System.Text.Json;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Mcp;

/// <summary>配置存储窄接口（依赖倒置，测试给内存替身）。</summary>
public interface IMcpServerConfigStore
{
    string ConfigPath { get; }

    IReadOnlyList<McpServerConfig> List();

    McpServerConfig? Get(string id);

    bool Contains(string id);

    /// <summary>新增或整体替换一个 server（含凭据明文；落盘前加密）。</summary>
    McpServerConfig Upsert(McpServerConfig config, IReadOnlyDictionary<string, string?>? secrets);

    bool SetEnabled(string id, bool enabled);

    bool Remove(string id);

    /// <summary>取凭据明文（仅注入瞬间使用；跨机器解密失败返回空串）。</summary>
    string GetSecretPlain(string id, string key);

    IReadOnlyList<McpCredentialViewDto> GetCredentialViews(McpServerConfig config);
}

/// <summary>
/// servers.json 唯一出口：读写 + 凭据三态 + 原子写。
/// 不建立连接、不判断健康；坏 JSON 回默认空文档并记日志，不阻断启动。
/// </summary>
public sealed class McpServerConfigStore : IMcpServerConfigStore
{
    private readonly object _sync = new();
    private McpConfigDocument _cache = McpConfigDocument.Empty();
    private bool _loaded;

    public McpServerConfigStore(string configPath)
    {
        ConfigPath = configPath ?? string.Empty;
    }

    public string ConfigPath { get; }

    public IReadOnlyList<McpServerConfig> List()
    {
        lock (_sync)
        {
            EnsureLoaded();
            return _cache.Servers.ToList();
        }
    }

    public McpServerConfig? Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_sync)
        {
            EnsureLoaded();
            return _cache.Servers.FirstOrDefault(s =>
                string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)
            );
        }
    }

    public bool Contains(string id) => Get(id) != null;

    /// <summary>
    /// 保存配置：明文凭据经 DPAPI 加密后落盘，前端只见掩码。
    /// secrets 中值为空/空白的项表示清空该凭据。
    /// </summary>
    public McpServerConfig Upsert(
        McpServerConfig config,
        IReadOnlyDictionary<string, string?>? secrets
    )
    {
        lock (_sync)
        {
            EnsureLoaded();
            string? error = McpConfigDocumentParser.Validate(config);
            if (error != null)
            {
                throw new McpConfigValidationException(error);
            }

            // 新增凭据键归属与其传输类型对应的凭据区，避免本地启动被注入请求头。
            bool stdio = string.Equals(
                config.Transport,
                McpTransports.Stdio,
                StringComparison.OrdinalIgnoreCase
            );
            var env = BuildCredentials(config.Env, secrets, config.Id, "env", stdio);
            var headers = BuildCredentials(config.Headers, secrets, config.Id, "header", !stdio);
            var saved = McpConfigDocumentParser.Normalize(
                config with
                {
                    Env = env,
                    Headers = headers,
                    CreatedAtUtc =
                        config.CreatedAtUtc == default
                            ? DateTimeOffset.UtcNow
                            : config.CreatedAtUtc,
                }
            );

            var remaining = _cache
                .Servers.Where(s =>
                    !string.Equals(s.Id, saved.Id, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            int replaced = _cache.Servers.Count - remaining.Count;
            if (replaced == 0 && _cache.Servers.Count >= McpConfigDocumentParser.MaxServers)
            {
                throw new McpConfigValidationException(
                    $"MCP server 数量已达上限 {McpConfigDocumentParser.MaxServers}。"
                );
            }
            var servers = remaining;
            servers.Add(saved);
            _cache = new McpConfigDocument(McpConfigDocumentParser.CurrentVersion, servers);
            Flush();
            return saved;
        }
    }

    public bool SetEnabled(string id, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_sync)
        {
            EnsureLoaded();
            var target = _cache.Servers.FirstOrDefault(s =>
                string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (target == null)
            {
                return false;
            }

            if (target.Enabled == enabled)
            {
                return false;
            }

            var servers = _cache
                .Servers.Select(s =>
                    string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)
                        ? s with
                        {
                            Enabled = enabled
                        }
                        : s
                )
                .ToList();
            _cache = new McpConfigDocument(McpConfigDocumentParser.CurrentVersion, servers);
            Flush();
            return true;
        }
    }

    public bool Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        lock (_sync)
        {
            EnsureLoaded();
            var remaining = _cache
                .Servers.Where(s => !string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
                .ToList();
            int n = _cache.Servers.Count - remaining.Count;
            if (n > 0)
            {
                _cache = new McpConfigDocument(McpConfigDocumentParser.CurrentVersion, remaining);
                Flush();
            }

            return n > 0;
        }
    }

    public string GetSecretPlain(string id, string key)
    {
        var config = Get(id);
        if (config == null || string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var field = config
            .Env.Concat(config.Headers)
            .FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
        return field == null || !field.HasValue
            ? string.Empty
            : SecretProtector.Unprotect(field.Encrypted);
    }

    public IReadOnlyList<McpCredentialViewDto> GetCredentialViews(McpServerConfig config)
    {
        if (config == null)
        {
            return Array.Empty<McpCredentialViewDto>();
        }

        return config
            .Env.Select(c => new McpCredentialViewDto(c.Key, c.Masked, c.HasValue))
            .OrderBy(d => d.Key, StringComparer.Ordinal)
            .ToList();
    }

    private List<McpCredential> BuildCredentials(
        IReadOnlyList<McpCredential>? existing,
        IReadOnlyDictionary<string, string?>? secrets,
        string serverId,
        string scope,
        bool includeNewKeys
    )
    {
        var result = new List<McpCredential>();
        foreach (var item in existing ?? Array.Empty<McpCredential>())
        {
            if (string.IsNullOrWhiteSpace(item.Key))
            {
                continue;
            }

            string? plain = null;
            if (secrets != null)
            {
                foreach (var kv in secrets)
                {
                    if (string.Equals(kv.Key, item.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        plain = kv.Value;
                        break;
                    }
                }
            }

            if (plain == null)
            {
                // 未提交新明文：保留原密文三态。
                result.Add(item);
                continue;
            }

            if (string.IsNullOrEmpty(plain))
            {
                // 显式清空：丢弃该凭据。
                continue;
            }

            result.Add(
                new McpCredential(
                    item.Key,
                    item.ValueTemplate,
                    SecretProtector.Protect(plain),
                    SecretProtector.MaskSecret(plain),
                    HasValue: true
                )
            );
        }

        if (secrets == null || !includeNewKeys)
        {
            return result;
        }

        // secrets 中出现但配置里没有的键：新增凭据项。
        foreach (var kv in secrets)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrEmpty(kv.Value))
            {
                continue;
            }

            bool exists = result.Any(c =>
                string.Equals(c.Key, kv.Key, StringComparison.OrdinalIgnoreCase)
            );
            if (exists)
            {
                continue;
            }

            result.Add(
                new McpCredential(
                    kv.Key,
                    null,
                    SecretProtector.Protect(kv.Value),
                    SecretProtector.MaskSecret(kv.Value),
                    HasValue: true
                )
            );
        }

        return result;
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        string? json = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(ConfigPath) && File.Exists(ConfigPath))
            {
                json = File.ReadAllText(ConfigPath);
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"读取 MCP 配置失败，已回退空配置：{HaloLogger.MaskSensitiveText(ex.Message)}");
        }

        if (!McpConfigDocumentParser.TryParse(json, out var doc, out string? error))
        {
            HaloLogger.App.Warn($"MCP 配置无效，已回退空配置：{error}");
            return;
        }

        _cache = doc;
        if (error != null)
        {
            HaloLogger.App.Warn($"MCP 配置部分条目被拒绝：{error}");
        }
    }

    private void Flush()
    {
        try
        {
            AtomicFileWriter.WriteJsonAtomic(ConfigPath, _cache);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error($"写入 MCP 配置失败：{HaloLogger.MaskSensitiveText(ex.Message)}", ex);
        }
    }
}

/// <summary>配置校验失败（桥层转 INVALID_ARGS / MCP_CONFIG_ERROR）。</summary>
public sealed class McpConfigValidationException : Exception
{
    public McpConfigValidationException(string message)
        : base(message) { }
}

/// <summary>把任意 JSON 文本解析为配置文档（桥层入参用）。</summary>
public static class McpConfigJsonReader
{
    public static bool TryRead(string? json, out McpServerConfig? config, out string? error)
    {
        config = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "配置 JSON 不能为空。";
            return false;
        }

        try
        {
            config = JsonSerializer.Deserialize<McpServerConfig>(
                json,
                HaloJsonOptions.IndentedCamelCase
            );
        }
        catch (JsonException ex)
        {
            error = $"配置 JSON 解析失败：{ex.Message}";
            return false;
        }

        if (config == null)
        {
            error = "配置 JSON 解析为空。";
            return false;
        }

        error = McpConfigDocumentParser.Validate(config);
        return error == null;
    }
}

/// <summary>从桥层入参 JSON 中读取 secrets 字典（凭据 key → 明文；空串表示清空）。</summary>
public static class McpSecretPayloadReader
{
    public static IReadOnlyDictionary<string, string?>? TryRead(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (
                doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("secrets", out var secretsEl)
                || secretsEl.ValueKind != JsonValueKind.Object
            )
            {
                return null;
            }

            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in secretsEl.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(prop.Name))
                {
                    continue;
                }

                result[prop.Name] =
                    prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()
                        : prop.Value.ValueKind == JsonValueKind.Null
                            ? null
                            : prop.Value.GetRawText();
            }

            return result.Count > 0 ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
