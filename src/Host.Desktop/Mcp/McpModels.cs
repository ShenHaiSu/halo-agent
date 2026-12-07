using System.Text.Json;
using System.Text.Json.Nodes;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Mcp;

/// <summary>凭据项三态：落盘密文 / 前端掩码 / 是否有值；明文绝不落盘。</summary>
public sealed record McpCredential(
    string Key,
    string? ValueTemplate,
    string Encrypted,
    string Masked,
    bool HasValue
);

/// <summary>单个 MCP server 的配置快照（不可变；变更是「重新生成 + 原子写」）。</summary>
public sealed record McpServerConfig(
    string Id,
    string Name,
    bool Enabled,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    string? Url,
    IReadOnlyList<McpCredential> Env,
    IReadOnlyList<McpCredential> Headers,
    int TimeoutSeconds,
    bool RequireConfirm,
    DateTimeOffset CreatedAtUtc
);

/// <summary>servers.json 根文档。</summary>
public sealed record McpConfigDocument(int Version, IReadOnlyList<McpServerConfig> Servers)
{
    public static McpConfigDocument Empty() => new(1, Array.Empty<McpServerConfig>());
}

/// <summary>传输类型常量（配置值与前端 DTO 共用）。</summary>
public static class McpTransports
{
    public const string Stdio = "stdio";
    public const string Sse = "sse";
    public const string StreamableHttp = "streamable-http";

    public static bool IsKnown(string? value) =>
        string.Equals(value, Stdio, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, Sse, StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, StreamableHttp, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// servers.json 解析与校验：失败返回错误串而非抛异常；坏项被拒绝但不影响其它项。
/// </summary>
public static class McpConfigDocumentParser
{
    public const int CurrentVersion = 1;
    public const int MaxServers = 128;
    public const int MaxToolsPerServer = 200;
    public const int DefaultTimeoutSeconds = 30;
    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 600;
    public const int MaxNameLength = 80;
    public const int MaxArgs = 64;
    public const int MaxEnvEntries = 64;
    public const int MaxHeaders = 32;
    public const int MaxValueBytes = 4096;

    /// <summary>连接、调用与发现三类超时上限（毫秒）：调用与发现取用户配置与默认值较大者，连接取用户配置缺省时回落 10 秒。</summary>
    public const int ConnectTimeoutMs = 10_000;
    public const int CallTimeoutMs = 100_000;
    public const int DiscoveryTimeoutMs = 30_000;

    private static readonly System.Text.RegularExpressions.Regex IdPattern =
        new(@"^[a-zA-Z][a-zA-Z0-9_-]{0,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex EnvKeyPattern =
        new(@"^[a-zA-Z_][a-zA-Z0-9_]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex HeaderKeyPattern =
        new(@"^[a-zA-Z0-9][a-zA-Z0-9-]*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>解析 JSON 文本；坏 JSON 返回 false 并给出错误串。</summary>
    public static bool TryParse(string? json, out McpConfigDocument document, out string? error)
    {
        document = McpConfigDocument.Empty();
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        McpConfigDocument? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<McpConfigDocument>(
                json,
                HaloJsonOptions.IndentedCamelCase
            );
        }
        catch (JsonException ex)
        {
            error = $"servers.json 解析失败：{ex.Message}";
            return false;
        }

        if (parsed?.Servers == null)
        {
            error = "servers.json 缺少 servers 数组。";
            return false;
        }

        if (parsed.Version > CurrentVersion)
        {
            error = AppendError(
                error,
                $"servers.json 版本 {parsed.Version} 高于当前支持的 {CurrentVersion}，已逐条校验保留可用项。"
            );
        }

        var accepted = new List<McpServerConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in parsed.Servers)
        {
            if (server == null)
            {
                continue;
            }

            string? itemError = Validate(server, seen);
            if (itemError != null)
            {
                error = AppendError(error, itemError);
                continue;
            }

            if (
                server.TimeoutSeconds < MinTimeoutSeconds
                || server.TimeoutSeconds > MaxTimeoutSeconds
            )
            {
                error = AppendError(
                    error,
                    $"server '{server.Id}' 的 timeoutSeconds 越界，已归一到默认值 {DefaultTimeoutSeconds}。"
                );
            }

            accepted.Add(Normalize(server));
        }

        document = new McpConfigDocument(CurrentVersion, accepted);
        return accepted.Count > 0 || error == null;
    }

    /// <summary>校验单个 server 配置；通过返回 null。</summary>
    public static string? Validate(McpServerConfig s, ISet<string>? seenIds = null)
    {
        if (string.IsNullOrWhiteSpace(s.Id) || !IdPattern.IsMatch(s.Id))
        {
            return $"server id '{s.Id}' 非法（需以字母开头，仅含字母数字下划线与连字符，最长 64）。";
        }

        if (seenIds != null)
        {
            foreach (string existing in seenIds)
            {
                if (string.Equals(existing, s.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return $"server id '{s.Id}' 重复。";
                }
            }

            seenIds.Add(s.Id);
        }

        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > MaxNameLength)
        {
            return $"server '{s.Id}' 的 name 为空或超过 {MaxNameLength} 字。";
        }

        if (!McpTransports.IsKnown(s.Transport))
        {
            return $"server '{s.Id}' 的 transport '{s.Transport}' 不受支持。";
        }

        string? oversized = RejectOversizedValue(s);
        if (oversized != null)
        {
            return oversized;
        }

        return ValidateTransportFields(s);
    }

    /// <summary>按传输类型互斥校验连接字段；通过返回 null。</summary>
    private static string? ValidateTransportFields(McpServerConfig s)
    {
        bool stdio = string.Equals(
            s.Transport,
            McpTransports.Stdio,
            StringComparison.OrdinalIgnoreCase
        );
        if (stdio)
        {
            if (string.IsNullOrWhiteSpace(s.Command))
            {
                return $"stdio server '{s.Id}' 缺少 command。";
            }

            if (s.Command.Contains("..", StringComparison.Ordinal))
            {
                return $"stdio server '{s.Id}' 的 command 不得包含父目录引用。";
            }

            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                return $"stdio server '{s.Id}' 不得配置 url。";
            }

            if (s.Headers != null && s.Headers.Count > 0)
            {
                return $"stdio server '{s.Id}' 不得配置 headers。";
            }

            if (s.Args != null && s.Args.Count > MaxArgs)
            {
                return $"stdio server '{s.Id}' 的 args 超过 {MaxArgs} 项上限。";
            }

            if (s.Env != null && s.Env.Count > MaxEnvEntries)
            {
                return $"stdio server '{s.Id}' 的 env 超过 {MaxEnvEntries} 项上限。";
            }

            if (s.Env != null)
            {
                foreach (McpCredential credential in s.Env)
                {
                    if (
                        string.IsNullOrWhiteSpace(credential.Key)
                        || !EnvKeyPattern.IsMatch(credential.Key)
                    )
                    {
                        return $"stdio server '{s.Id}' 的 env 键名非法（字母或下划线开头，仅字母数字下划线）。";
                    }
                }
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(s.Url) || !IsWellFormedHttpUrl(s.Url))
        {
            return $"server '{s.Id}' 的 url 必须是含主机的 http(s) 地址。";
        }

        if (!string.IsNullOrWhiteSpace(s.Command))
        {
            return $"server '{s.Id}' 使用网络传输时不得配置 command。";
        }

        if (s.Args != null && s.Args.Count > 0)
        {
            return $"server '{s.Id}' 使用网络传输时不得配置 args。";
        }

        if (s.Env != null && s.Env.Count > 0)
        {
            return $"server '{s.Id}' 使用网络传输时不得配置 env。";
        }

        if (s.Headers != null && s.Headers.Count > MaxHeaders)
        {
            return $"server '{s.Id}' 的 headers 超过 {MaxHeaders} 项上限。";
        }

        if (s.Headers != null)
        {
            foreach (McpCredential credential in s.Headers)
            {
                if (
                    string.IsNullOrWhiteSpace(credential.Key)
                    || !HeaderKeyPattern.IsMatch(credential.Key)
                )
                {
                    return $"server '{s.Id}' 的 headers 键名非法（字母或数字开头，仅字母数字与连字符）。";
                }
            }
        }

        return null;
    }

    /// <summary>连接地址须为绝对 http(s) 地址且携带主机名。</summary>
    private static bool IsWellFormedHttpUrl(string url)
    {
        if (
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !uri.IsWellFormedOriginalString()
        )
        {
            return false;
        }

        return true;
    }

    /// <summary>各文本字段按字节长度封顶；超限拒绝但不回显原文。</summary>
    private static string? RejectOversizedValue(McpServerConfig s)
    {
        if (ExceedsByteLimit(s.Id) || ExceedsByteLimit(s.Name))
        {
            return $"server '{s.Id}' 的标识文本超过 {MaxValueBytes} 字节上限。";
        }

        if (ExceedsByteLimit(s.Command) || ExceedsByteLimit(s.Url))
        {
            return $"server '{s.Id}' 的连接文本超过 {MaxValueBytes} 字节上限。";
        }

        if (s.Args != null)
        {
            foreach (string arg in s.Args)
            {
                if (ExceedsByteLimit(arg))
                {
                    return $"server '{s.Id}' 的 args 存在超过 {MaxValueBytes} 字节上限的项。";
                }
            }
        }

        if (s.Env != null)
        {
            foreach (McpCredential credential in s.Env)
            {
                if (ExceedsByteLimit(credential.Key))
                {
                    return $"server '{s.Id}' 的 env 存在超过 {MaxValueBytes} 字节上限的键。";
                }
            }
        }

        if (s.Headers != null)
        {
            foreach (McpCredential credential in s.Headers)
            {
                if (ExceedsByteLimit(credential.Key))
                {
                    return $"server '{s.Id}' 的 headers 存在超过 {MaxValueBytes} 字节上限的键。";
                }
            }
        }

        return null;
    }

    private static bool ExceedsByteLimit(string? value) =>
        value != null && System.Text.Encoding.UTF8.GetByteCount(value) > MaxValueBytes;

    /// <summary>超时越界归一到默认值；集合置空避免 null 元素。</summary>
    public static McpServerConfig Normalize(McpServerConfig s)
    {
        int timeout =
            s.TimeoutSeconds < MinTimeoutSeconds || s.TimeoutSeconds > MaxTimeoutSeconds
                ? DefaultTimeoutSeconds
                : s.TimeoutSeconds;
        return s with
        {
            TimeoutSeconds = timeout,
            Args = s.Args ?? Array.Empty<string>(),
            Env = s.Env ?? Array.Empty<McpCredential>(),
            Headers = s.Headers ?? Array.Empty<McpCredential>(),
        };
    }

    private static string AppendError(string? current, string item) =>
        current == null ? item : current + "；" + item;
}

/// <summary>前端凭据视图（掩码 + 是否有值，绝不含明文或密文）。</summary>
public sealed record McpCredentialViewDto(string Key, string Masked, bool HasValue);

/// <summary>前端列表项 DTO（状态与工具数来自内存运行态）。</summary>
public sealed record McpServerListItemDto(
    string Id,
    string Name,
    bool Enabled,
    string Transport,
    string Status,
    int ToolCount,
    string? ErrorMessage
);

/// <summary>
/// 前端详情 DTO（扁平结构，与前端 McpServerDetail extends McpServerListItem 对齐）。
/// 列表字段在顶层，凭据只见掩码。
/// </summary>
public sealed record McpServerDetailDto(
    string Id,
    string Name,
    bool Enabled,
    string Transport,
    string Status,
    int ToolCount,
    string? ErrorMessage,
    string? Command,
    IReadOnlyList<string> Args,
    string? Url,
    int TimeoutSeconds,
    bool RequireConfirm,
    IReadOnlyList<McpCredentialViewDto> Env,
    IReadOnlyList<McpCredentialViewDto> Headers
);

/// <summary>远端工具视图（供设置页工具列表）。</summary>
public sealed record McpToolViewDto(
    string ExternalName,
    string RemoteName,
    string Description,
    string ParametersJson = ""
);

/// <summary>生命周期操作结果（桥信封直接透传）。</summary>
public sealed record McpOpResult(bool Ok, string? Code = null, string? Message = null)
{
    public static McpOpResult Success(string? message = null) => new(true, null, message);

    public static McpOpResult Fail(string code, string message) => new(false, code, message);
}

/// <summary>工具参数 Schema 归一：递归补齐缺失的 required 空数组；坏 JSON 与非对象原样返回。</summary>
public static class McpSchemaNormalizer
{
    private static readonly string[] ListKeys = { "anyOf", "oneOf", "allOf" };

    /// <summary>
    /// 递归补齐每个对象型 schema 缺失的 required（空数组，不改变可选语义）；幂等。
    /// 中继侧严格模式要求对象 schema 显式携带 required，缺失会被拒绝。
    /// </summary>
    public static string Normalize(string? parametersJson)
    {
        if (string.IsNullOrWhiteSpace(parametersJson))
        {
            return parametersJson ?? string.Empty;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(parametersJson);
        }
        catch (JsonException)
        {
            return parametersJson;
        }
        catch (ArgumentException)
        {
            return parametersJson;
        }

        if (root is not JsonObject rootObject)
        {
            return parametersJson;
        }

        bool changed = false;
        WalkSchema(rootObject, ref changed);
        return changed ? rootObject.ToJsonString() : parametersJson;
    }

    private static void WalkSchema(JsonObject schema, ref bool changed)
    {
        if (!schema.ContainsKey("required"))
        {
            schema["required"] = new JsonArray();
            changed = true;
        }

        if (
            schema.TryGetPropertyValue("properties", out JsonNode? props)
            && props is JsonObject propsObject
        )
        {
            foreach (var entry in propsObject)
            {
                if (entry.Value is JsonObject child)
                {
                    WalkSchema(child, ref changed);
                }
            }
        }

        WalkChild(schema, "items", ref changed);
        WalkChild(schema, "additionalProperties", ref changed);

        if (
            schema.TryGetPropertyValue("prefixItems", out JsonNode? prefix)
            && prefix is JsonArray prefixArray
        )
        {
            WalkItems(prefixArray, ref changed);
        }

        foreach (string key in ListKeys)
        {
            if (schema.TryGetPropertyValue(key, out JsonNode? list) && list is JsonArray array)
            {
                WalkItems(array, ref changed);
            }
        }
    }

    private static void WalkChild(JsonObject schema, string key, ref bool changed)
    {
        if (!schema.TryGetPropertyValue(key, out JsonNode? node))
        {
            return;
        }

        if (node is JsonObject child)
        {
            WalkSchema(child, ref changed);
        }
        else if (node is JsonArray array)
        {
            WalkItems(array, ref changed);
        }
    }

    private static void WalkItems(JsonArray array, ref bool changed)
    {
        foreach (JsonNode? item in array)
        {
            if (item is JsonObject child)
            {
                WalkSchema(child, ref changed);
            }
        }
    }
}
