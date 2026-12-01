using System.Net.Http.Headers;
using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Mcp;

/// <summary>
/// SSE / Streamable HTTP 传输共用工具：JSON-RPC 帧组装、Header 凭据注入、SSE 事件解析。
/// 只管字节通道，不懂 MCP 语义（握手/工具发现交 <see cref="McpProtocolClient"/>）。
/// 凭据解密后注入真实值，明文不落日志、不进 DTO。
/// </summary>
internal static class McpHttpTransportShared
{
    /// <summary>构造带 id 的请求帧（params 可空）。</summary>
    public static Dictionary<string, object?> BuildRequest(
        string method,
        JsonElement? parameters,
        int id
    )
    {
        var frame = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters.HasValue)
        {
            frame["params"] = parameters.Value.Clone();
        }

        return frame;
    }

    /// <summary>构造无 id 的通知帧。</summary>
    public static Dictionary<string, object?> BuildNotification(
        string method,
        JsonElement? parameters
    )
    {
        var frame = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters.HasValue)
        {
            frame["params"] = parameters.Value.Clone();
        }

        return frame;
    }

    public static string Encode(Dictionary<string, object?> frame) =>
        JsonSerializer.Serialize(frame, HaloJsonOptions.CompactCamelCase);

    /// <summary>
    /// 把配置里的 header 凭据解密后注入请求；valueTemplate 含 {{token}} 占位则替换为明文，
    /// 否则以明文作为整段值。跨机器解密失败返回空串并记日志，不阻断请求。
    /// </summary>
    public static void ApplyHeaders(
        HttpRequestMessage request,
        McpServerConfig config,
        string serverId
    )
    {
        foreach (var credential in config.Headers ?? Array.Empty<McpCredential>())
        {
            if (string.IsNullOrWhiteSpace(credential.Key))
            {
                continue;
            }

            string plain = SecretProtector.Unprotect(credential.Encrypted);
            if (string.IsNullOrEmpty(plain))
            {
                HaloLogger.App.Warn($"MCP server '{serverId}' 的请求头凭据 '{credential.Key}' 无法解密，已跳过。");
                continue;
            }

            string template = credential.ValueTemplate ?? string.Empty;
            string value = template.Contains("{{token}}", StringComparison.Ordinal)
                ? template.Replace("{{token}}", plain, StringComparison.Ordinal)
                : plain;

            request.Headers.TryAddWithoutValidation(credential.Key, value);
        }
    }

    /// <summary>
    /// 逐行读取 SSE 流，对每个事件回调 (eventName, data)。
    /// data 多行以 '\n' 连接；遇到空行视为事件结束并触发回调。
    /// </summary>
    public static async Task ReadSseAsync(
        TextReader reader,
        CancellationToken ct,
        Action<string?, string> onEvent
    )
    {
        string? eventName = null;
        var data = new System.Text.StringBuilder();
        bool hasData = false;

        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (line.Length == 0)
                {
                    if (hasData)
                    {
                        onEvent(eventName, data.ToString());
                    }

                    eventName = null;
                    data.Clear();
                    hasData = false;
                    continue;
                }

                if (line.StartsWith(':'))
                {
                    // 注释行，忽略。
                    continue;
                }

                int colon = line.IndexOf(':');
                string field = colon < 0 ? line : line[..colon];
                string raw = colon < 0 ? string.Empty : line[(colon + 1)..];
                if (raw.Length > 0 && raw[0] == ' ')
                {
                    raw = raw[1..];
                }

                if (field == "event")
                {
                    eventName = raw;
                }
                else if (field == "data")
                {
                    if (hasData)
                    {
                        data.Append('\n');
                    }

                    data.Append(raw);
                    hasData = true;
                }
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"MCP SSE 读取中断：{HaloLogger.MaskSensitiveText(ex.Message)}");
        }

        // 流结束前若仍有未触发的事件，补发一次。
        if (hasData)
        {
            onEvent(eventName, data.ToString());
        }
    }
}
