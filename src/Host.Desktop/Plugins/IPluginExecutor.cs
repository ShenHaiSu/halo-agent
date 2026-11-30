using Host.Desktop.Tools;

namespace Host.Desktop.Plugins;

/// <summary>插件执行结果（Adapter 与执行器之间的窄契约；Output 回模型前统一经 ToolOutputGuard）。</summary>
public sealed record PluginExecResult(
    bool Success,
    string Output,
    string? ErrorCode = null,
    string? ErrorMessage = null
)
{
    public static PluginExecResult Ok(string output) => new(true, output ?? string.Empty);

    public static PluginExecResult Fail(string code, string message) =>
        new(false, string.Empty, code, message);
}

/// <summary>
/// 插件执行抽象：把「怎么执行」与「工具契约适配」解耦。
/// P0 受信任实现按声明命令直接执行；P1 沙箱实现经回环通道调子进程。Adapter 只依赖本接口，升级不改。
/// </summary>
public interface IPluginExecutor
{
    Task<PluginExecResult> ExecuteAsync(
        PluginToolDeclaration declaration,
        string normalizedArgsJson,
        ToolContext context,
        CancellationToken ct
    );
}

/// <summary>
/// 缺省执行器：注册桥方法时未注入执行器（如纯目录单测）使用，分派时返回结构化失败，绝不抛异常。
/// </summary>
public sealed class UnavailablePluginExecutor : IPluginExecutor
{
    public Task<PluginExecResult> ExecuteAsync(
        PluginToolDeclaration declaration,
        string normalizedArgsJson,
        ToolContext context,
        CancellationToken ct
    ) => Task.FromResult(PluginExecResult.Fail(PluginErrorCodes.ExecError, "该插件方法未绑定执行器，无法调用。"));
}

/// <summary>错误码常量（与异常映射表一致，前后端可预期）。</summary>
public static class PluginErrorCodes
{
    public const string PermissionDenied = "PLUGIN_PERMISSION_DENIED";
    public const string PathOutsideWorkspace = "PLUGIN_PATH_OUTSIDE_WORKSPACE";
    public const string ExecError = "PLUGIN_EXEC_ERROR";
    public const string Timeout = "PLUGIN_TIMEOUT";
    public const string Cancelled = "CANCELLED";
    public const string Disabled = "PLUGIN_DISABLED";
    public const string HostCrashed = "PLUGIN_HOST_CRASHED";
}
