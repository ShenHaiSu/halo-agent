using System.Text.Json;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools;

namespace Host.Desktop.Plugins;

/// <summary>桥方法分派结果（成功带 JsonElement 数据；失败带稳定错误码与脱敏说明）。</summary>
public sealed record PluginMethodInvokeResult(
    bool Ok,
    JsonElement Data,
    string? ErrorCode = null,
    string? ErrorMessage = null
)
{
    public static PluginMethodInvokeResult Success(JsonElement data) => new(true, data);

    public static PluginMethodInvokeResult Fail(string code, string message) =>
        new(false, default, code, message);
}

/// <summary>
/// 通用 invoke 分派器：参数校验 → 解析 → 权限 → 契约校验 → 超时 CTS → 执行 → 结果映射。
/// 全程 try/catch，异常转结构化码，绝不越宿主边界抛出（分册 07 §4）。
/// </summary>
public sealed class PluginMethodDispatcher
{
    private readonly PluginMethodRegistry _registry;
    private readonly int _defaultTimeoutMs;
    private readonly Func<RegisteredPluginMethod, string?>? _permissionGuard;

    /// <summary>
    /// permissionGuard 返回拒绝原因（非空即拒绝，映射为 PLUGIN_PERMISSION_DENIED）；
    /// 缺省不拦截，由宿主注入基于清单权限的策略，便于测试与扩展。
    /// </summary>
    public PluginMethodDispatcher(
        PluginMethodRegistry registry,
        int defaultTimeoutMs = 30_000,
        Func<RegisteredPluginMethod, string?>? permissionGuard = null
    )
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _defaultTimeoutMs = defaultTimeoutMs > 0 ? defaultTimeoutMs : 30_000;
        _permissionGuard = permissionGuard;
    }

    public async Task<PluginMethodInvokeResult> InvokeAsync(
        string method,
        string argsJson,
        CancellationToken ct = default
    )
    {
        // 1) 参数校验。
        if (string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(argsJson))
        {
            return PluginMethodInvokeResult.Fail("INVALID_ARGS", "方法名与参数不能为空。");
        }

        // 2) 解析：未命中 → 未找到。
        if (!_registry.TryResolve(method, out var registered))
        {
            return PluginMethodInvokeResult.Fail(
                "PLUGIN_METHOD_NOT_FOUND",
                $"插件方法 '{method}' 不存在或未启用。"
            );
        }

        // 3) 权限检查：由宿主注入的清单权限策略裁决。
        string? denyReason = _permissionGuard?.Invoke(registered);
        if (denyReason != null)
        {
            return PluginMethodInvokeResult.Fail("PLUGIN_PERMISSION_DENIED", denyReason);
        }

        // 4) 参数契约校验（复用四步语义，不污染全局 schema 表）。
        var validated = PluginMethodArgsValidator.Validate(
            registered.Declaration.ParametersJson,
            argsJson
        );
        if (!validated.Ok)
        {
            return PluginMethodInvokeResult.Fail("INVALID_ARGS", validated.Error!);
        }

        // 5) 超时 CTS + 6) 执行；取消/超时/异常分别映射。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_defaultTimeoutMs));
        try
        {
            var toolDecl = new PluginToolDeclaration(
                registered.Declaration.Method,
                registered.Declaration.Method,
                registered.Declaration.ParametersJson,
                "direct",
                registered.Declaration.Command
            );
            var context = new ToolContext();
            var exec = await registered
                .Executor.ExecuteAsync(
                    toolDecl,
                    validated.NormalizedJson,
                    context,
                    timeoutCts.Token
                )
                .ConfigureAwait(false);

            if (!exec.Success)
            {
                return PluginMethodInvokeResult.Fail(
                    string.IsNullOrWhiteSpace(exec.ErrorCode)
                        ? "PLUGIN_INVOKE_ERROR"
                        : exec.ErrorCode!,
                    exec.ErrorMessage ?? "插件方法执行失败。"
                );
            }
            return PluginMethodInvokeResult.Success(ParseOutput(exec.Output));
        }
        catch (OperationCanceledException)
        {
            return PluginMethodInvokeResult.Fail(
                ct.IsCancellationRequested ? PluginErrorCodes.Cancelled : PluginErrorCodes.Timeout,
                ct.IsCancellationRequested ? "调用已取消。" : "插件方法调用超时。"
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("InvokePluginMethod failed", ex);
            return PluginMethodInvokeResult.Fail(
                "PLUGIN_INVOKE_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    private static JsonElement ParseOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return JsonDocument.Parse("null").RootElement.Clone();
        }
        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // 非 JSON 文本（如脚本 stdout）包装为字符串，保证桥信封数据始终是合法 JSON。
            return JsonSerializer.SerializeToElement(output);
        }
    }
}
