using System.Text.Json;
using System.Text.Json.Serialization;
using HaloAgent.Core.Models;
using Host.Desktop.Core.Models;

namespace Host.Desktop.Infrastructure.Storage;

/// <summary>
/// 导出文档专用序列化配置：在统一小驼峰紧凑格式之上，把代理配置收敛为「无密码」形态，
/// 确保序列化结果里根本不存在任何密码字段名（回归护栏据此断言）。
/// </summary>
public static class ProviderExportJsonOptions
{
    public static readonly JsonSerializerOptions Options = Build();

    private static JsonSerializerOptions Build()
    {
        var options = new JsonSerializerOptions(HaloJsonOptions.CompactCamelCase)
        {
            Converters = { new ExportProxySecretlessConverter() }
        };
        return options;
    }
}

/// <summary>
/// 代理配置导出转换器：只写连接参数（协议/主机/端口/认证用户名/绕过列表），
/// 密码三态既不写出也不接受读入，从结构上杜绝密文外泄。
/// </summary>
public sealed class ExportProxySecretlessConverter : JsonConverter<ManualProxyConfig>
{
    public override ManualProxyConfig Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;
        var proxy = new ManualProxyConfig();

        if (root.TryGetProperty("scheme", out JsonElement scheme))
        {
            proxy.Scheme = scheme.GetString() ?? "http";
        }

        if (root.TryGetProperty("host", out JsonElement host))
        {
            proxy.Host = host.GetString() ?? "127.0.0.1";
        }

        if (root.TryGetProperty("port", out JsonElement port) && port.TryGetInt32(out int p))
        {
            proxy.Port = p;
        }

        if (
            root.TryGetProperty("requiresAuth", out JsonElement auth)
            && auth.ValueKind == JsonValueKind.True
        )
        {
            proxy.RequiresAuth = true;
        }

        if (root.TryGetProperty("username", out JsonElement username))
        {
            proxy.Username = username.GetString();
        }

        if (root.TryGetProperty("bypassList", out JsonElement bypass))
        {
            proxy.BypassList = bypass.GetString() ?? string.Empty;
        }

        if (
            root.TryGetProperty("bypassOnLocal", out JsonElement local)
            && local.ValueKind == JsonValueKind.False
        )
        {
            proxy.BypassOnLocal = false;
        }

        return proxy;
    }

    public override void Write(
        Utf8JsonWriter writer,
        ManualProxyConfig value,
        JsonSerializerOptions options
    )
    {
        writer.WriteStartObject();
        writer.WriteString("scheme", value.Scheme);
        writer.WriteString("host", value.Host);
        writer.WriteNumber("port", value.Port);
        writer.WriteBoolean("requiresAuth", value.RequiresAuth);
        writer.WriteString("username", value.Username);
        writer.WriteString("bypassList", value.BypassList);
        writer.WriteBoolean("bypassOnLocal", value.BypassOnLocal);
        writer.WriteEndObject();
    }
}
