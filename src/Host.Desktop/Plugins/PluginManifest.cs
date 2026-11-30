using System.Reflection;
using System.Text;
using System.Text.Json;
using Host.Desktop.Tools.Validation;

namespace Host.Desktop.Plugins;

/// <summary>插件清单：不可变事实快照，构造后只读；解析与校验集中在 TryParse，返回错误串不抛异常。</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Version,
    string? Description,
    string Kind,
    PluginCapabilities Capabilities,
    IReadOnlyList<string> Permissions,
    string? MinHostVersion
);

public sealed record PluginCapabilities(
    IReadOnlyList<PluginToolDeclaration> Tools,
    IReadOnlyList<PluginMethodDeclaration> BridgeMethods,
    IReadOnlyList<PluginUiDeclaration> Ui
);

public sealed record PluginToolDeclaration(
    string Name,
    string Description,
    string ParametersJson,
    string Exposure,
    string? Command
);

public sealed record PluginMethodDeclaration(string Method, string ParametersJson, string? Command);

public sealed record PluginUiDeclaration(string Slot, string Entry);

/// <summary>清单解析与校验（失败模式见设计：坏清单降级为 Error，不抛到启动链）。</summary>
public static class PluginManifestParser
{
    public const int MaxIdLength = 48;
    public const int MaxTools = 50;
    public const int MaxMethods = 50;
    public const int MaxUiDeclarations = 8;
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 200;

    public static readonly string[] KnownPermissions =
    {
        "workspace.read",
        "workspace.write",
        "network.outbound",
        "secret.use",
        "ui.render",
    };

    private static readonly string[] KnownKinds = { "trusted", "sandboxed" };
    private static readonly string[] KnownExposures = { "direct", "hidden", "disabled" };

    /// <summary>
    /// 解析 plugin.json。成功返回 true；失败返回错误串。参数为可选宿主版本（默认取程序集版本），便于测试。
    /// 坏能力（parametersJson 非法）跳过该能力，不影响插件其余部分。
    /// </summary>
    public static bool TryParse(
        string? json,
        out PluginManifest? manifest,
        out string? error,
        string? hostVersion = null
    )
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "清单内容为空。";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "清单根节点必须是 JSON 对象。";
                return false;
            }

            string id = ReadString(root, "id") ?? string.Empty;
            if (!IsValidId(id))
            {
                error = $"插件 id 非法（须为 2~48 位小写字母/数字/连字符，且以字母或数字开头）：'{id}'。";
                return false;
            }

            string name = ReadString(root, "name") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "插件 name 不能为空。";
                return false;
            }
            if (name.Length > MaxNameLength)
            {
                error = $"插件 name 超过 {MaxNameLength} 字符上限。";
                return false;
            }

            string version = ReadString(root, "version") ?? string.Empty;
            if (!IsSemanticVersion(version))
            {
                error = $"插件 version 非语义化 MAJOR.MINOR.PATCH：'{version}'。";
                return false;
            }

            string description = ReadString(root, "description") ?? string.Empty;
            if (description.Length > MaxDescriptionLength)
            {
                error = $"插件 description 超过 {MaxDescriptionLength} 字符上限。";
                return false;
            }

            string kind = (ReadString(root, "kind") ?? "trusted").ToLowerInvariant();
            if (!KnownKinds.Contains(kind, StringComparer.Ordinal))
            {
                error = $"未知插件 kind：'{kind}'（仅 trusted/sandboxed）。";
                return false;
            }

            string? minHostVersion = ReadString(root, "minHostVersion");
            if (minHostVersion != null)
            {
                if (!IsSemanticVersion(minHostVersion))
                {
                    error = $"minHostVersion 非语义化版本：'{minHostVersion}'。";
                    return false;
                }
                var host = Version.TryParse(hostVersion ?? ResolveHostVersion(), out var hv)
                    ? hv
                    : new Version(0, 6, 10);
                if (Version.TryParse(minHostVersion, out var need) && need > host)
                {
                    error = $"插件要求宿主版本 {minHostVersion}，当前宿主 {host} 过低，请升级宿主。";
                    return false;
                }
            }

            var permissions = ReadStringArray(root, "permissions")
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (
                !root.TryGetProperty("capabilities", out var capEl)
                || capEl.ValueKind != JsonValueKind.Object
            )
            {
                error = "缺少 capabilities 对象。";
                return false;
            }

            var tools = ParseTools(capEl);
            if (tools.Count > MaxTools)
            {
                error = $"工具声明超过 {MaxTools} 条上限。";
                return false;
            }
            var methods = ParseMethods(capEl);
            if (methods.Count > MaxMethods)
            {
                error = $"桥方法声明超过 {MaxMethods} 条上限。";
                return false;
            }
            var ui = ParseUi(capEl);
            if (ui.Count > MaxUiDeclarations)
            {
                error = $"UI 声明超过 {MaxUiDeclarations} 条上限。";
                return false;
            }

            manifest = new PluginManifest(
                id,
                name,
                version,
                string.IsNullOrWhiteSpace(description) ? null : description,
                kind,
                new PluginCapabilities(tools, methods, ui),
                permissions,
                minHostVersion
            );
            return true;
        }
        catch (JsonException ex)
        {
            error = $"清单 JSON 解析失败：{ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"清单解析异常：{ex.Message}";
            return false;
        }
    }

    private static IReadOnlyList<PluginToolDeclaration> ParseTools(JsonElement capEl)
    {
        var list = new List<PluginToolDeclaration>();
        if (!capEl.TryGetProperty("tools", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string name = ReadString(el, "name") ?? string.Empty;
            string parametersJson =
                ReadString(el, "parametersJson") ?? "{\"type\":\"object\",\"properties\":{}}";
            // 坏 schema 跳过该能力，插件其余能力仍可用。
            if (
                string.IsNullOrWhiteSpace(name)
                || DynamicSchemaParser.TryParseObjectSchema(parametersJson) == null
            )
            {
                continue;
            }
            string exposure = (ReadString(el, "exposure") ?? "hidden").ToLowerInvariant();
            if (!KnownExposures.Contains(exposure, StringComparer.Ordinal))
            {
                exposure = "hidden";
            }
            list.Add(
                new PluginToolDeclaration(
                    name,
                    ReadString(el, "description") ?? name,
                    parametersJson,
                    exposure,
                    ReadString(el, "command")
                )
            );
        }
        return list;
    }

    private static IReadOnlyList<PluginMethodDeclaration> ParseMethods(JsonElement capEl)
    {
        var list = new List<PluginMethodDeclaration>();
        if (
            !capEl.TryGetProperty("bridgeMethods", out var arr)
            || arr.ValueKind != JsonValueKind.Array
        )
        {
            return list;
        }
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string method = ReadString(el, "method") ?? string.Empty;
            string parametersJson =
                ReadString(el, "parametersJson") ?? "{\"type\":\"object\",\"properties\":{}}";
            if (string.IsNullOrWhiteSpace(method))
            {
                continue;
            }
            list.Add(
                new PluginMethodDeclaration(method, parametersJson, ReadString(el, "command"))
            );
        }
        return list;
    }

    private static IReadOnlyList<PluginUiDeclaration> ParseUi(JsonElement capEl)
    {
        var list = new List<PluginUiDeclaration>();
        if (!capEl.TryGetProperty("ui", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string slot = ReadString(el, "slot") ?? string.Empty;
            string entry = ReadString(el, "entry") ?? string.Empty;
            // 槽位白名单 + entry 路径安全：只接受 plugin-panel + 相对路径（不含 ../ 或绝对路径）。
            if (!string.Equals(slot, "plugin-panel", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(entry) || entry.Contains("..", StringComparison.Ordinal))
            {
                continue;
            }
            if (entry.StartsWith('/') || entry.StartsWith('\\') || entry.Contains(':'))
            {
                continue;
            }
            list.Add(new PluginUiDeclaration(slot, entry));
        }
        return list;
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static IEnumerable<string> ReadStringArray(JsonElement el, string name)
    {
        if (el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in arr.EnumerateArray())
            {
                if (
                    v.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString())
                )
                {
                    yield return v.GetString()!;
                }
            }
        }
    }

    private static bool IsLowerAsciiDigitOrLetter(char c) =>
        (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

    private static bool IsValidId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length < 2 || id.Length > MaxIdLength)
        {
            return false;
        }
        if (!IsLowerAsciiDigitOrLetter(id[0]))
        {
            return false;
        }
        foreach (char c in id)
        {
            if (!IsLowerAsciiDigitOrLetter(c) && c != '-')
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSemanticVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        var parts = value.Split('.');
        return parts.Length == 3 && parts.All(p => p.Length > 0 && p.All(IsAsciiDigit));
    }

    private static string ResolveHostVersion()
    {
        try
        {
            var info = typeof(PluginManifestParser)
                .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                var clean = plus > 0 ? info[..plus] : info;
                if (IsSemanticVersion(clean))
                {
                    return clean;
                }
            }
        }
        catch
        {
            // 读取程序集版本失败时回退到锁定基线，不影响启动。
        }
        return "0.6.10";
    }
}

/// <summary>插件能力对外名归一：小写、非 [a-z0-9_-] 转 '_'、截断到 48 字符；前缀隔离内置工具。</summary>
public static class PluginNaming
{
    public const int MaxSegmentLength = 48;

    public static string NormalizeSegment(string? value)
    {
        var sb = new StringBuilder(Math.Min(value?.Length ?? 0, MaxSegmentLength));
        foreach (char ch in (value ?? string.Empty).ToLowerInvariant())
        {
            bool ok =
                (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';
            sb.Append(ok ? ch : '_');
        }
        string result = sb.ToString();
        return result.Length > MaxSegmentLength ? result[..MaxSegmentLength] : result;
    }

    public static string ToolName(string id, string toolName) =>
        $"plugin_{NormalizeSegment(id)}_{NormalizeSegment(toolName)}";

    public static string MethodName(string id, string method) =>
        $"{NormalizeSegment(id)}.{NormalizeSegment(method)}";

    /// <summary>归一后同名时追加 _2/_3 后缀，保证全局唯一。</summary>
    public static string EnsureUnique(string name, ISet<string> used, StringComparer comparer)
    {
        if (used.Add(name))
        {
            return name;
        }
        for (int i = 2; ; i++)
        {
            var candidate = $"{name}_{i}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
