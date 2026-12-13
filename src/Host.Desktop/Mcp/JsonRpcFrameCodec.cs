using System.Collections.Concurrent;
using System.Text.Json;

namespace Host.Desktop.Mcp;

/// <summary>
/// newline-delimited JSON 帧编解码（stdio 传输与宿主侧共用）。
/// 单行长度上限防超长输出拖垮通道；坏帧返回 null 由调用方跳过。
/// </summary>
public static class McpJsonRpcFrameCodec
{
    public const int MaxFrameChars = 8 * 1024 * 1024;

    public static string Encode<T>(T frame) =>
        JsonSerializer.Serialize(
            frame,
            HaloAgent.Infrastructure.Storage.HaloJsonOptions.CompactCamelCase
        );

    public static JsonElement? Decode(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxFrameChars)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>取帧的 id（无 id 的通知返回 false）。</summary>
    public static bool TryGetId(JsonElement frame, out int id)
    {
        id = 0;
        if (frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty("id", out var idEl))
        {
            if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out int n))
            {
                id = n;
                return true;
            }

            if (idEl.ValueKind == JsonValueKind.String && int.TryParse(idEl.GetString(), out int s))
            {
                id = s;
                return true;
            }
        }

        return false;
    }

    /// <summary>取反向请求的方法名（无 method 段返回 false）。</summary>
    public static bool TryGetMethod(JsonElement frame, out string method)
    {
        method = string.Empty;
        if (
            frame.ValueKind == JsonValueKind.Object
            && frame.TryGetProperty("method", out var methodEl)
            && methodEl.ValueKind == JsonValueKind.String
        )
        {
            method = methodEl.GetString() ?? string.Empty;
            return !string.IsNullOrEmpty(method);
        }

        return false;
    }

    /// <summary>是否为带 error 段的响应帧。</summary>
    public static bool TryGetError(JsonElement frame, out int code, out string message)
    {
        code = 0;
        message = string.Empty;
        if (
            frame.ValueKind == JsonValueKind.Object
            && frame.TryGetProperty("error", out var err)
            && err.ValueKind == JsonValueKind.Object
        )
        {
            if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number)
            {
                code = c.TryGetInt32(out int n) ? n : 0;
            }

            if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
            {
                message = m.GetString() ?? string.Empty;
            }

            return true;
        }

        return false;
    }

    /// <summary>取帧的 result 段（无则返回 null）。</summary>
    public static JsonElement? TryGetResult(JsonElement frame)
    {
        if (frame.ValueKind == JsonValueKind.Object && frame.TryGetProperty("result", out var r))
        {
            return r.Clone();
        }

        return null;
    }
}

/// <summary>传输层异常（进程启动失败、通道断开、写失败）。</summary>
public sealed class McpTransportException : Exception
{
    public McpTransportException(string message, Exception? inner = null)
        : base(message, inner) { }
}

/// <summary>协议层异常（JSON-RPC error、握手失败），保留原始错误码便于排查。</summary>
public sealed class McpProtocolException : Exception
{
    public McpProtocolException(int code, string message)
        : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}

/// <summary>子进程通道意外断开（崩溃/被 kill）。</summary>
public sealed class McpServerExitedException : Exception
{
    public McpServerExitedException(string serverId)
        : base($"MCP server '{serverId}' 的进程已退出。")
    {
        ServerId = serverId;
    }

    public string ServerId { get; }
}

/// <summary>在途请求集合：按 id 关联响应；通道断开时统一唤醒等待方。</summary>
internal sealed class PendingRequestSet
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly string _serverId;

    public PendingRequestSet(string serverId) => _serverId = serverId;

    public int Count => _pending.Count;

    public TaskCompletionSource<JsonElement> Add(int id)
    {
        var tcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _pending[id] = tcs;
        return tcs;
    }

    public void TryComplete(int id, JsonElement result)
    {
        if (_pending.TryGetValue(id, out var tcs))
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetResult(result);
        }
    }

    public void TryFail(int id, Exception ex)
    {
        if (_pending.TryGetValue(id, out var tcs))
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetException(ex);
        }
    }

    /// <summary>通道断开：全部等待方置为进程退出异常。</summary>
    public void Break()
    {
        foreach (var kv in _pending)
        {
            _pending.TryRemove(kv.Key, out _);
            kv.Value.TrySetException(new McpServerExitedException(_serverId));
        }
    }

    /// <summary>释放：全部等待方置为取消异常。</summary>
    public void CancelAll()
    {
        foreach (var kv in _pending)
        {
            _pending.TryRemove(kv.Key, out _);
            kv.Value.TrySetCanceled();
        }
    }
}
