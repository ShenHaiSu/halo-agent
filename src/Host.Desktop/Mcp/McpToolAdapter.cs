using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Safety;

namespace Host.Desktop.Mcp;

/// <summary>
/// 把远端 MCP tool 包装成宿主 IToolHandler：唯一合法接入方式是
/// ToolRegistry.Register → ToolRegistry.DispatchAsync → ToolPipeline。
/// 只做「远端 tool → 宿主工具契约」翻译 + 尽力而为的路径复核 + 异常映射，不写连接管理、不抛异常。
/// </summary>
public sealed class McpToolAdapter : IToolHandler
{
    private const int SettleGraceMs = 3000;

    private readonly string _serverId;
    private readonly string _serverName;
    private readonly string _remoteName;
    private readonly string _remoteDescription;
    private readonly string _inputSchemaJson;
    private readonly IMcpProtocolInvoker _invoker;
    private readonly Func<bool> _isHealthy;
    private readonly Func<string?, bool> _exists;
    private readonly bool _requireConfirm;
    private readonly McpCallRegistry? _callRegistry;
    private readonly Func<
        string,
        string,
        (bool Ok, string? Code, string? Message)
    >? _preInvokeCheck;

    public McpToolAdapter(
        string externalName,
        string serverId,
        string serverName,
        string remoteName,
        string remoteDescription,
        string inputSchemaJson,
        IMcpProtocolInvoker invoker,
        Func<bool>? isHealthy = null,
        Func<string?, bool>? exists = null,
        bool requireConfirm = false,
        McpCallRegistry? callRegistry = null,
        Func<string, string, (bool Ok, string? Code, string? Message)>? preInvokeCheck = null
    )
    {
        Name = externalName ?? string.Empty;
        _serverId = serverId ?? string.Empty;
        _serverName = serverName ?? serverId ?? string.Empty;
        _remoteName = remoteName ?? string.Empty;
        _remoteDescription = remoteDescription ?? string.Empty;
        string rawSchema = string.IsNullOrWhiteSpace(inputSchemaJson)
            ? "{\"type\":\"object\",\"properties\":{}}"
            : inputSchemaJson;
        _inputSchemaJson = McpSchemaNormalizer.Normalize(rawSchema);
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _isHealthy = isHealthy ?? (() => true);
        _exists = exists ?? (path => !string.IsNullOrWhiteSpace(path));
        _requireConfirm = requireConfirm;
        _callRegistry = callRegistry;
        _preInvokeCheck = preInvokeCheck;
    }

    public string Name { get; }

    public string Description => $"[MCP:{_serverName}] {_remoteDescription}";

    /// <summary>远端工具名（供设置页工具列表展示）。</summary>
    public string RemoteName => _remoteName;

    public string ServerId => _serverId;

    /// <summary>归一后的输入参数 Schema（供设置页列表与发现摘要直接复用）。</summary>
    internal string InputSchemaJson => _inputSchemaJson;

    public ToolDefinition GetDefinition() =>
        new(Name, Description, _inputSchemaJson)
        {
            Exposure = ToolExposure.Hidden,
            Category = "mcp",
            PromptBrief = _remoteDescription,
        };

    public async Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    )
    {
        if (IsReadOnlyPlan(context.Mode))
        {
            return ToolResult.FailCode(McpErrorCodes.ToolDenied, "plan 模式下不允许调用 MCP 工具。");
        }

        var invocationCheck = _preInvokeCheck?.Invoke(_serverId, _remoteName);
        if (invocationCheck.HasValue && !invocationCheck.Value.Ok)
        {
            return ToolResult.FailCode(
                invocationCheck.Value.Code ?? McpErrorCodes.Unavailable,
                invocationCheck.Value.Message ?? $"MCP 工具 '{_remoteName}' 暂不可用。"
            );
        }

        if (!_isHealthy())
        {
            return ToolResult.FailCode(
                McpErrorCodes.Disconnected,
                $"MCP server '{_serverName}' 连接不可用（工具 '{_remoteName}'）。请检查服务器状态后重试。"
            );
        }

        if (!_exists(_remoteName))
        {
            return ToolResult.FailCode(
                McpErrorCodes.ToolNotFound,
                $"MCP 工具 '{_remoteName}' 不在 server '{_serverName}' 的发现列表中。"
            );
        }

        JsonElement arguments;
        try
        {
            arguments = string.IsNullOrWhiteSpace(call?.ArgumentsJson)
                ? JsonDocument.Parse("{}").RootElement
                : JsonDocument.Parse(call!.ArgumentsJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            // 不再吞成 {}：坏 JSON 直接判 INVALID_JSON_ARGUMENTS，附前 200 字符脱敏摘要，便于定位丢参位置。
            string raw = call?.ArgumentsJson ?? string.Empty;
            string snippet = raw.Length > 200 ? raw.Substring(0, 200) : raw;
            string safe = HaloLogger.MaskSensitiveText(snippet);
            return ToolResult.FailCode(
                McpErrorCodes.InvalidJsonArguments,
                $"MCP 工具 '{_remoteName}' 的参数不是合法 JSON：{safe}。请修正 JSON 后重试。",
                payloadJson: System.Text.Json.JsonSerializer.Serialize(
                    new { tool = _remoteName, received = safe }
                )
            );
        }

        // 路径类参数「尽力而为」校验：越界直接拒绝，无路径语义的工具不误伤。
        var pathFail = CheckPaths(arguments, context);
        if (pathFail != null)
        {
            return pathFail;
        }

        // 审计形状摘要（键集合 + 长度，绝不含参数值），确认门短路/异常同样落盘。
        string argShape = BuildArgShape(arguments);

        // 调用前确认门：RequireConfirm 为总开关，关闭则全不弹；开启后仅风险关键词（破坏性动词）命中才弹。
        // 开关显式关闭（MCP_CONFIRM_V2=0/false/off/no）时回退历史宽口径（或逻辑），仅作紧急退路。
        bool needConfirm = McpConfirmV2.IsEnabled
            ? _requireConfirm && ConfirmPolicy.MatchesRiskKeywords(_remoteName)
            : _requireConfirm || ConfirmPolicy.Matches(_remoteName, arguments);
        if (needConfirm)
        {
            var confirm = await ConfirmGateFlow
                .AwaitAsync(
                    context.SessionId,
                    _serverName,
                    _remoteName,
                    context.CancellationToken,
                    ct
                )
                .ConfigureAwait(false);
            if (confirm == ConfirmOutcome.Denied)
            {
                return ToolResult.FailCode(
                    McpErrorCodes.ConfirmDenied,
                    $"用户已拒绝执行 MCP 工具 '{_remoteName}'。"
                );
            }

            if (confirm == ConfirmOutcome.Timeout)
            {
                return ToolResult.FailCode(
                    McpErrorCodes.ConfirmTimeout,
                    $"MCP 工具 '{_remoteName}' 的调用确认超时，未执行。"
                );
            }

            if (confirm == ConfirmOutcome.Cancelled)
            {
                return ToolResult.FailCode(
                    McpErrorCodes.Cancelled,
                    $"MCP 工具 '{_remoteName}' 的调用确认被取消。"
                );
            }

            if (confirm == ConfirmOutcome.Unavailable)
            {
                if (McpConfirmV2.IsEnabled)
                {
                    return ToolResult.FailCode(
                        McpErrorCodes.ConfirmDenied,
                        $"MCP 工具 '{_remoteName}' 需要调用前确认，但当前无法挂起确认（缺少会话上下文或已有待确认项），已拒绝执行。"
                    );
                }

                // 无会话上下文（子代理/无会话）或已有待确认项：无法挂起确认，放行并告警，避免误伤主链路。
                HaloLogger.App.Warn($"MCP 工具 '{_remoteName}' 需要确认但无法挂起（缺少会话上下文或已有待确认项），已放行。");
            }
        }

        var startUtc = DateTimeOffset.UtcNow;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        CancellationToken linkedToken = ct;
        CancellationTokenSource? owned = null;
        if (_callRegistry != null)
        {
            linkedToken = _callRegistry.Link(
                context.SessionId,
                ct,
                context.CancellationToken,
                out owned
            );
        }
        else
        {
            owned = CancellationTokenSource.CreateLinkedTokenSource(ct, context.CancellationToken);
            linkedToken = owned.Token;
        }

        try
        {
            var result = await _invoker
                .CallToolAsync(_remoteName, arguments, linkedToken)
                .ConfigureAwait(false);
            var mapped = MapResult(result);
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                mapped.Success,
                mapped.ErrorCode,
                argShape
            );
            return mapped;
        }
        catch (OperationCanceledException)
        {
            bool cancelled = ct.IsCancellationRequested || linkedToken.IsCancellationRequested;
            // 写操作必须等远端停止确认后再结算：传输侧已唤醒全部等待方，此处留出收尾时间让审计落盘后再返回。
            await Task.Delay(SettleGraceMs).ConfigureAwait(false);
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                false,
                cancelled ? McpErrorCodes.Cancelled : McpErrorCodes.Timeout,
                argShape
            );
            return ToolResult.FailCode(
                cancelled ? McpErrorCodes.Cancelled : McpErrorCodes.Timeout,
                cancelled ? "MCP 工具调用已被取消。" : "MCP 工具调用超时。"
            );
        }
        catch (McpProtocolException ex)
        {
            string safe = HaloLogger.MaskSensitiveText(ex.Message);
            string code = $"MCP_{ex.Code}";
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                false,
                code,
                argShape
            );
            return ToolResult.FailCode(code, $"MCP 协议错误：{safe}");
        }
        catch (McpTransportException ex)
        {
            string safe = HaloLogger.MaskSensitiveText(ex.Message);
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                false,
                McpErrorCodes.TransportError,
                argShape
            );
            return ToolResult.FailCode(McpErrorCodes.TransportError, $"MCP 传输错误：{safe}");
        }
        catch (McpServerExitedException ex)
        {
            string safe = HaloLogger.MaskSensitiveText(ex.Message);
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                false,
                McpErrorCodes.Disconnected,
                argShape
            );
            return ToolResult.FailCode(McpErrorCodes.Disconnected, $"MCP 连接已断开：{safe}");
        }
        catch (Exception ex)
        {
            string safe = HaloLogger.MaskSensitiveText(ex.Message);
            McpAuditLog.Append(
                context.DataRoot,
                _serverId,
                _remoteName,
                startUtc,
                sw.ElapsedMilliseconds,
                false,
                McpErrorCodes.TransportError,
                argShape
            );
            return ToolResult.FailCode(McpErrorCodes.TransportError, $"MCP 工具调用异常：{safe}");
        }
        finally
        {
            // 调用结束摘除会话登记；整组停止只取消令牌不关共享连接（停止接线见后续远期验收）。
            if (_callRegistry != null)
            {
                _callRegistry.Release(context.SessionId, owned);
            }
            else
            {
                owned?.Dispose();
            }
        }
    }

    /// <summary>只读编排（plan/goal）下拒绝一切 MCP 调用；模式为空表示不限制。</summary>
    private static bool IsReadOnlyPlan(string? mode)
    {
        string m = (mode ?? string.Empty).Trim();
        return m.Equals("plan", StringComparison.OrdinalIgnoreCase)
            || m.Equals("goal", StringComparison.OrdinalIgnoreCase)
            || m.Equals("readonly", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>审计形状摘要：键集合 + JSON 长度，绝不含参数值明文。</summary>
    private static string BuildArgShape(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return "len=0";
        }

        var keys = arguments.EnumerateObject().Select(p => p.Name);
        return $"keys={string.Join(",", keys)};len={arguments.GetRawText().Length}";
    }

    private static ToolResult MapResult(CallToolResult result)
    {
        string text = result?.Text ?? string.Empty;
        if (result?.StructuredContentJson != null)
        {
            text = string.IsNullOrEmpty(text)
                ? result.StructuredContentJson
                : text + "\n" + result.StructuredContentJson;
        }

        if (result?.IsError == true)
        {
            return ToolResult.FailCode(
                McpErrorCodes.ToolError,
                string.IsNullOrEmpty(text) ? "MCP 工具返回错误（无详细信息）。" : text
            );
        }

        // TODO: 图片直通前端图片通道（附件引用需落盘，适配器暂无图片持久化路径），当前先拼占位透出，不阻塞调用。
        if (result?.Images != null && result.Images.Count > 0)
        {
            string marks = string.Join(
                "\n",
                result.Images.Select(i => $"[image: {i.MimeType}, {i.Data?.Length ?? 0}]")
            );
            text = string.IsNullOrEmpty(text) ? marks : text + "\n" + marks;
        }

        return ToolResult.Ok(text);
    }

    private ToolResult? CheckPaths(JsonElement arguments, ToolContext context)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var found = new List<string>();
        var foundKeys = new List<string>();
        foreach (var prop in arguments.EnumerateObject())
        {
            if (
                ConfirmPolicy.PathKeys.Contains(prop.Name, StringComparer.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String
            )
            {
                string? v = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    found.Add(v);
                    foundKeys.Add(prop.Name);
                }
            }
        }

        foreach (var raw in found)
        {
            // 远端路径语义无法完全判定：本机绝对路径且存在性可判定时按读校验，越界即拒。
            var check = PathSafetyValidator.ValidateRead(context.WorkspaceRoot, raw);
            if (!check.Allowed)
            {
                bool workspaceRootEmpty = string.IsNullOrWhiteSpace(context.WorkspaceRoot);
                return ToolResult.FailCode(
                    McpErrorCodes.PathOutsideWorkspace,
                    $"MCP 工具 '{_remoteName}' 的路径参数 '{raw}' 越出工作区：{check.Error}",
                    payloadJson: System.Text.Json.JsonSerializer.Serialize(
                        new
                        {
                            tool = _remoteName,
                            keys = foundKeys,
                            workspaceRootEmpty
                        }
                    )
                );
            }
        }

        return null;
    }
}

/// <summary>MCP 工具错误码（经 ToolExecutor 落盘与事件回推，前端工具卡一致展示）。</summary>
public static class McpErrorCodes
{
    public const string Disconnected = "MCP_DISCONNECTED";
    public const string PathOutsideWorkspace = "MCP_PATH_OUTSIDE_WORKSPACE";
    public const string Timeout = "MCP_TIMEOUT";
    public const string Cancelled = "CANCELLED";
    public const string TransportError = "MCP_TRANSPORT_ERROR";
    public const string ToolError = "MCP_TOOL_ERROR";
    public const string ServerNotFound = "MCP_SERVER_NOT_FOUND";
    public const string ConfigError = "MCP_CONFIG_ERROR";
    public const string ConnectError = "MCP_CONNECT_ERROR";
    public const string InvokeError = "MCP_INVOKE_ERROR";
    public const string Unsupported = "MCP_UNSUPPORTED";
    public const string ConfirmDenied = "MCP_CONFIRM_DENIED";
    public const string ConfirmTimeout = "MCP_CONFIRM_TIMEOUT";
    public const string ConfirmUnavailable = "MCP_CONFIRM_UNAVAILABLE";
    public const string InvalidJsonArguments = "INVALID_JSON_ARGUMENTS";
    public const string ToolNotFound = "MCP_TOOL_NOT_FOUND";
    public const string Unavailable = "MCP_UNAVAILABLE";
    public const string LimitExceeded = "MCP_LIMIT_EXCEEDED";
    public const string ToolDenied = "TOOL_DENIED";
}

/// <summary>工具名归一：小写、非 [a-z0-9_-] 转 '_'、截断；对外名带 mcp_ 前缀防撞名。</summary>
public static class McpNaming
{
    public const int MaxSegmentLength = 48;

    public static string NormalizeSegment(string? value)
    {
        var sb = new System.Text.StringBuilder(Math.Min(value?.Length ?? 0, MaxSegmentLength));
        foreach (char ch in (value ?? string.Empty).ToLowerInvariant())
        {
            bool ok =
                (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';
            sb.Append(ok ? ch : '_');
        }

        string result = sb.ToString();
        return result.Length > MaxSegmentLength ? result[..MaxSegmentLength] : result;
    }

    public static string ToolName(string serverId, string remoteName) =>
        $"mcp_{NormalizeSegment(serverId)}_{NormalizeSegment(remoteName)}";

    /// <summary>归一后同名追加 _2/_3 后缀，保证全局唯一。</summary>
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
