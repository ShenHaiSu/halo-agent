using System.Diagnostics;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools;
using Host.Desktop.Tools.Process;

namespace Host.Desktop.Plugins;

/// <summary>
/// P0 受信任插件执行器：按清单 declaration.Command 在工作目录（插件目录）内启动进程。
/// 命令首 token 白名单约束（复用 exec_command 的安全约定）；超时 kill；异常一律转 FailCode。
/// P1 将由沙箱实现替换同一 IPluginExecutor 接口，Adapter 无需改动。
/// </summary>
public sealed class TrustedPluginExecutor : IPluginExecutor
{
    private static readonly string[] AllowedFirstTokens =
    {
        "python",
        "py",
        "python3",
        "node",
        "cmd",
        "echo",
    };

    private readonly string _pluginDirectory;
    private readonly int _defaultTimeoutMs;

    public TrustedPluginExecutor(string pluginDirectory, int defaultTimeoutMs = 30_000)
    {
        _pluginDirectory = pluginDirectory ?? string.Empty;
        _defaultTimeoutMs = defaultTimeoutMs > 0 ? defaultTimeoutMs : 30_000;
    }

    public async Task<PluginExecResult> ExecuteAsync(
        PluginToolDeclaration declaration,
        string normalizedArgsJson,
        ToolContext context,
        CancellationToken ct
    )
    {
        string command = declaration.Command?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(command))
        {
            // 无 command 的纯声明式能力：把归一化参数原样回显，便于示例插件端到端验证链路。
            return PluginExecResult.Ok(normalizedArgsJson);
        }

        string firstToken = ExtractFirstToken(command).ToLowerInvariant();
        if (!AllowedFirstTokens.Contains(firstToken, StringComparer.OrdinalIgnoreCase))
        {
            return PluginExecResult.Fail(
                PluginErrorCodes.PermissionDenied,
                $"插件命令首 token '{firstToken}' 不在允许列表内。"
            );
        }

        try
        {
            string workDir = Directory.Exists(_pluginDirectory)
                ? _pluginDirectory
                : (
                    string.IsNullOrWhiteSpace(context.WorkspaceRoot)
                        ? Path.GetTempPath()
                        : context.WorkspaceRoot
                );

            // 命令参数（归一化 JSON）通过环境变量传递给插件脚本，避免 shell 拼接注入。
            var psi = CommandRunnerProbe.BuildCmdStartInfo(command, workDir);
            psi.Environment["HALO_PLUGIN_ARGS"] = normalizedArgsJson;

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                return PluginExecResult.Fail(
                    PluginErrorCodes.ExecError,
                    $"插件命令启动失败：'{Masked(command)}'。"
                );
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_defaultTimeoutMs));

            Task<string> outTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errTask = process.StandardError.ReadToEndAsync();

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                return PluginExecResult.Fail(
                    ct.IsCancellationRequested
                        ? PluginErrorCodes.Cancelled
                        : PluginErrorCodes.Timeout,
                    $"插件命令超时（>{_defaultTimeoutMs}ms）或已取消：'{Masked(command)}'。"
                );
            }

            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            string output = string.IsNullOrWhiteSpace(stderr)
                ? stdout
                : string.IsNullOrWhiteSpace(stdout)
                    ? stderr
                    : stdout + Environment.NewLine + stderr;

            return process.ExitCode == 0
                ? PluginExecResult.Ok(output)
                : PluginExecResult.Fail(
                    PluginErrorCodes.ExecError,
                    $"插件命令退出码 {process.ExitCode}：{HaloLogger.MaskSensitiveText(output)}"
                );
        }
        catch (OperationCanceledException)
        {
            return PluginExecResult.Fail(PluginErrorCodes.Cancelled, "插件命令执行被取消。");
        }
        catch (Exception ex)
        {
            return PluginExecResult.Fail(
                PluginErrorCodes.ExecError,
                $"插件命令执行异常：{HaloLogger.MaskSensitiveText(ex.Message)}"
            );
        }
    }

    private static string ExtractFirstToken(string command)
    {
        string s = command.TrimStart();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 0 ? s[1..end] : s.Trim('"');
        }
        int space = s.IndexOfAny(new[] { ' ', '\t' });
        string token = space > 0 ? s[..space] : s;
        return Path.GetFileName(token);
    }

    private static string Masked(string command) =>
        HaloLogger.MaskSensitiveText(command.Length > 120 ? command[..120] + "..." : command);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程已退出或无权限 kill，忽略。
        }
    }
}
