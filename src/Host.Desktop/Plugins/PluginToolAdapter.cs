using System.Text.Json;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Safety;

namespace Host.Desktop.Plugins;

/// <summary>
/// 把插件的 tool 声明包装成宿主 IToolHandler：唯一合法接入方式是 ToolRegistry.Register → ToolPipeline。
/// 只做「声明→工具契约」翻译 + 尽力而为的权限/路径复核 + 异常映射，不写进程管理、不抛异常。
/// </summary>
public sealed class PluginToolAdapter : IToolHandler
{
    private static readonly string[] PathKeys =
    {
        "file_path",
        "path",
        "dir",
        "directory",
        "target_path",
        "file",
        "uri",
    };

    private readonly PluginToolDeclaration _declaration;
    private readonly IPluginExecutor _executor;
    private readonly IReadOnlyList<string> _permissions;
    private readonly string _pluginName;
    private readonly bool _enabled;

    public PluginToolAdapter(
        string externalName,
        string pluginName,
        PluginToolDeclaration declaration,
        IReadOnlyList<string> permissions,
        IPluginExecutor executor,
        bool enabled = true
    )
    {
        Name = externalName ?? string.Empty;
        _pluginName = pluginName ?? string.Empty;
        _declaration = declaration ?? throw new ArgumentNullException(nameof(declaration));
        _permissions = permissions ?? Array.Empty<string>();
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _enabled = enabled;
    }

    public string Name { get; }

    public string Description => $"[Plugin:{_pluginName}] {_declaration.Description}";

    public ToolDefinition GetDefinition() =>
        new(Name, Description, _declaration.ParametersJson)
        {
            Exposure = _declaration.Exposure.Equals("direct", StringComparison.OrdinalIgnoreCase)
                ? ToolExposure.Direct
                : ToolExposure.Hidden,
            Category = "plugin",
            PromptBrief = _declaration.Description,
        };

    public async Task<ToolResult> ExecuteAsync(
        ToolCallDto call,
        ToolContext context,
        CancellationToken ct = default
    )
    {
        if (!_enabled)
        {
            return ToolResult.FailCode(PluginErrorCodes.Disabled, $"插件工具 '{Name}' 所属插件未启用。");
        }

        try
        {
            string normalized = string.IsNullOrWhiteSpace(call?.ArgumentsJson)
                ? "{}"
                : call!.ArgumentsJson!;

            // 1) 路径类参数检查（尽力而为）：命中路径键时按清单权限决定读/写校验。
            var pathFail = CheckPaths(normalized, context);
            if (pathFail != null)
            {
                return pathFail;
            }

            // 2) 委托执行；超时/取消与执行异常统一映射（凭据注入由执行器按 secret.use 权限处理）。
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                context.CancellationToken
            );
            var exec = await _executor
                .ExecuteAsync(_declaration, normalized, context, timeoutCts.Token)
                .ConfigureAwait(false);

            if (exec.Success)
            {
                return ToolResult.Ok(exec.Output ?? string.Empty);
            }

            string code = string.IsNullOrWhiteSpace(exec.ErrorCode)
                ? PluginErrorCodes.ExecError
                : exec.ErrorCode!;
            return ToolResult.FailCode(code, exec.ErrorMessage ?? "插件工具执行失败。");
        }
        catch (OperationCanceledException)
        {
            return ToolResult.FailCode(
                ct.IsCancellationRequested ? PluginErrorCodes.Cancelled : PluginErrorCodes.Timeout,
                "插件工具执行被取消或超时。"
            );
        }
        catch (Exception ex)
        {
            var safe = Host.Desktop.Infrastructure.Logging.HaloLogger.MaskSensitiveText(ex.Message);
            return ToolResult.FailCode(PluginErrorCodes.ExecError, $"插件工具执行异常：{safe}");
        }
    }

    private bool HasPermission(string permission) =>
        _permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);

    private ToolResult? CheckPaths(string normalizedJson, ToolContext context)
    {
        Dictionary<string, JsonElement> args;
        try
        {
            using var doc = JsonDocument.Parse(normalizedJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            args = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                // Clone：JsonElement 引用 doc 底层内存，doc 释放后必须独立持有才能再读。
                args[p.Name] = p.Value.Clone();
            }
        }
        catch
        {
            return null;
        }

        bool hasPathArg = args.Any(kv =>
            PathKeys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)
            && kv.Value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(kv.Value.GetString())
        );
        if (!hasPathArg)
        {
            return null;
        }

        bool wantsWrite = HasPermission("workspace.write");
        if (!wantsWrite && !HasPermission("workspace.read"))
        {
            return ToolResult.FailCode(
                PluginErrorCodes.PermissionDenied,
                $"插件工具 '{Name}' 使用了路径参数，但清单未声明 workspace.read/workspace.write 权限。"
            );
        }

        foreach (var kv in args)
        {
            if (
                !PathKeys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)
                || kv.Value.ValueKind != JsonValueKind.String
            )
            {
                continue;
            }
            string? raw = kv.Value.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var check = wantsWrite
                ? PathSafetyValidator.ValidateWrite(context.WorkspaceRoot, raw)
                : PathSafetyValidator.ValidateRead(context.WorkspaceRoot, raw);
            if (!check.Allowed)
            {
                return ToolResult.FailCode(
                    PluginErrorCodes.PathOutsideWorkspace,
                    $"插件工具 '{Name}' 的路径参数 '{raw}' 越出工作区：{check.Error}"
                );
            }
        }
        return null;
    }
}
