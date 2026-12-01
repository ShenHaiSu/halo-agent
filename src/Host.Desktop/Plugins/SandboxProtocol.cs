using System.Text.Json;
using Host.Desktop.Infrastructure.Storage;

namespace Host.Desktop.Plugins;

/// <summary>宿主 → 沙箱子进程请求（newline-delimited JSON-RPC 帧）。</summary>
public sealed record SandboxRequest(
    int Id,
    string Method,
    string Command,
    string ArgsJson,
    string ParametersJson
);

/// <summary>沙箱子进程 → 宿主响应。</summary>
public sealed record SandboxResponse(
    int Id,
    bool Ok,
    string Output,
    string? ErrorCode,
    string? ErrorMessage
);

/// <summary>子进程通道意外断开（崩溃/被 kill），宿主侧映射为 PLUGIN_HOST_CRASHED。</summary>
public sealed class SandboxProcessExitedException : Exception
{
    public SandboxProcessExitedException(string pluginDirectory)
        : base($"插件沙箱进程已退出：'{pluginDirectory}'。")
    {
        PluginDirectory = pluginDirectory;
    }

    public string PluginDirectory { get; }
}

/// <summary>
/// newline-delimited JSON 帧编解码（宿主与子进程共用，与 stdio 帧设计一致）。
/// 单行长度上限防超长输出拖垮通道。
/// </summary>
public static class SandboxFrameCodec
{
    public const int MaxFrameChars = 4 * 1024 * 1024;

    public static string Encode<T>(T frame) =>
        JsonSerializer.Serialize(frame, HaloJsonOptions.CompactCamelCase);

    public static T? Decode<T>(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxFrameChars)
        {
            return default;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(line, HaloJsonOptions.CompactCamelCase);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
