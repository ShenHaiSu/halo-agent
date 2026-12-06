using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Mcp;

/// <summary>
/// MCP 调用与连接审计：每次工具调用与每次连接各追加一行到 &lt;DataRoot&gt;/config/mcp/audit.jsonl。
/// 只记录 serverId / tool / 时间 / 耗时 / 成败 / 错误码，绝不含参数明文与凭据。
/// 追加写入；写失败只记 Warn，绝不影响调用本身。
/// </summary>
public static class McpAuditLog
{
    private static readonly object Sync = new();

    /// <summary>审计文件路径（&lt;DataRoot&gt;/config/mcp/audit.jsonl）。</summary>
    public static string ResolvePath(string? dataRoot) =>
        System.IO.Path.Combine(
            string.IsNullOrWhiteSpace(dataRoot) ? System.IO.Path.GetTempPath() : dataRoot!,
            "config",
            "mcp",
            "audit.jsonl"
        );

    /// <summary>写一条审计记录（无参数明文/凭据）。任何异常都吞掉，不影响调用。</summary>
    public static void Append(
        string? dataRoot,
        string serverId,
        string tool,
        DateTimeOffset startUtc,
        long durationMs,
        bool success,
        string? code,
        string? argShape = null
    )
    {
        try
        {
            var record = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["serverId"] = serverId ?? string.Empty,
                ["tool"] = tool ?? string.Empty,
                ["startUtc"] = startUtc.ToString("O"),
                ["durationMs"] = durationMs,
                ["success"] = success,
                ["code"] = success ? null : (code ?? string.Empty),
                // 形状摘要（键集合 + 长度），绝不含参数值明文；老库无此列仍可解析（可空）。
                ["argShape"] = argShape,
            };

            string line = JsonSerializer.Serialize(record, HaloJsonOptions.CompactCamelCase);
            string path = ResolvePath(dataRoot);
            lock (Sync)
            {
                string? dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }

                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"写入 MCP 审计失败：{HaloLogger.MaskSensitiveText(ex.Message)}");
        }
    }

    /// <summary>写一条连接审计记录（成功/失败各记一条），落入同一审计文件；只记传输名与工具数，不记凭据与连接串。</summary>
    public static void AppendConnect(
        string? dataRoot,
        string serverId,
        string transport,
        bool ok,
        int toolCount,
        long durationMs,
        string? errorCode
    )
    {
        try
        {
            var record = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["event"] = "connect",
                ["serverId"] = serverId ?? string.Empty,
                ["transport"] = transport ?? string.Empty,
                ["toolCount"] = toolCount,
                ["startUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["durationMs"] = durationMs,
                ["success"] = ok,
                ["code"] = ok ? null : (errorCode ?? string.Empty),
            };

            string line = JsonSerializer.Serialize(record, HaloJsonOptions.CompactCamelCase);
            string path = ResolvePath(dataRoot);
            lock (Sync)
            {
                string? dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }

                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            HaloLogger.App.Warn($"写入 MCP 审计失败：{HaloLogger.MaskSensitiveText(ex.Message)}");
        }
    }
}
