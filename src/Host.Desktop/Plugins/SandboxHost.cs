using System.Text;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Tools;

namespace Host.Desktop.Plugins;

/// <summary>
/// 插件沙箱子进程宿主入口：以 --plugin-host 启动，stdin/stdout 走 newline JSON-RPC 帧。
/// 只做「收帧 → 调执行器 → 回帧」的薄循环；进程崩溃/退出由宿主侧通道断开检测到。
/// </summary>
public static class SandboxHost
{
    public const string CommandLineFlag = "--plugin-host";

    /// <summary>供 Program 入口在最早期调用；返回进程退出码。</summary>
    public static int Run(string pluginDirectory)
    {
        // WinExe 无控制台句柄，设置 Console.Encoding 会抛 IOException；
        // 直接用标准流的字节句柄 + 显式 UTF8（无 BOM）读写，兼容重定向管道。
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8NoBom);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom)
        {
            AutoFlush = true,
        };

        var executor = new TrustedPluginExecutor(pluginDirectory);
        string? line;
        while ((line = input.ReadLine()) != null)
        {
            SandboxResponse response = HandleLine(line, executor);
            output.WriteLine(SandboxFrameCodec.Encode(response));
        }
        return 0;
    }

    /// <summary>单行处理：解析失败也要回帧，绝不因坏帧退出循环（崩溃检测依赖通道存活）。</summary>
    private static SandboxResponse HandleLine(string line, IPluginExecutor executor)
    {
        var request = SandboxFrameCodec.Decode<SandboxRequest>(line);
        if (request == null)
        {
            return new SandboxResponse(0, false, string.Empty, "INVALID_ARGS", "无法解析沙箱请求帧。");
        }

        try
        {
            var declaration = new PluginToolDeclaration(
                request.Method,
                request.Method,
                request.ParametersJson,
                "direct",
                request.Command
            );
            var result = executor
                .ExecuteAsync(
                    declaration,
                    request.ArgsJson,
                    new ToolContext(),
                    CancellationToken.None
                )
                .GetAwaiter()
                .GetResult();
            return result.Success
                ? new SandboxResponse(request.Id, true, result.Output, null, null)
                : new SandboxResponse(
                    request.Id,
                    false,
                    string.Empty,
                    result.ErrorCode ?? "PLUGIN_EXEC_ERROR",
                    result.ErrorMessage
                );
        }
        catch (Exception ex)
        {
            return new SandboxResponse(
                request.Id,
                false,
                string.Empty,
                "PLUGIN_EXEC_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }
}
