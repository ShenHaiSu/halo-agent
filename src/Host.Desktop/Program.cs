using System.Net;
using CefSharp;
using CefSharp.WinForms;
using HaloAgent.Infrastructure.Logging;
using HaloAgent.Infrastructure.Storage;
using Host.Desktop.Infrastructure.Process;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Startup;

namespace Host.Desktop;

internal static class Program
{
    internal static SingleInstanceGuard? GuardApp;
    internal static SingleInstanceGuard? GuardData;
    private const int SecondInstanceExitCode = 42;

    public static void ConfigureWin7CompatibleTls()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls13;
        }
        catch (NotSupportedException) { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        // 插件沙箱子进程入口：必须在单实例守卫/CEF 初始化之前分流，子进程只走 stdio 帧循环。
        if (
            args != null
            && args.Length >= 2
            && string.Equals(
                args[0],
                Host.Desktop.Plugins.SandboxHost.CommandLineFlag,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            Environment.ExitCode = Host.Desktop.Plugins.SandboxHost.Run(args[1]);
            return;
        }

        ProgramBoot.TraceStartup("stage=main-enter");
        if (
            !ProgramSingleInstance.TryAcquireAppGuard(
                ProgramBoot.TraceStartup,
                ProgramBoot.TryLogWarn
            )
        )
        {
            Environment.ExitCode = SecondInstanceExitCode;
            return;
        }
        ConfigureWin7CompatibleTls();
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) =>
            ProgramBoot.TryLogFatal("UI Thread Exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ProgramBoot.TryLogFatal("AppDomain Unhandled", e.ExceptionObject as Exception);
        StoragePathManager storage;
        try
        {
            storage = StoragePathManager.Initialize();
            HaloLogger.Initialize(
                storage.LogsDirectory,
                storage.LoadAppSettings().LogRetentionDays
            );
        }
        catch (Exception ex)
        {
            ProgramBoot.ShowFatalStartupError("存储初始化失败", ex);
            return;
        }
        HaloLogger.App.Info($"HaloAgent starting. DataRoot={storage.CurrentDataRoot}");
        if (
            !ProgramSingleInstance.TryAcquireDataGuard(
                storage.CurrentDataRoot,
                ProgramBoot.TraceStartup,
                ProgramBoot.TryLogWarn
            )
        )
        {
            Environment.ExitCode = SecondInstanceExitCode;
            return;
        }
        ProgramBoot.RefreshPythonSnapshotFireAndForget();
        var settings = ProgramBoot.BuildCefSettings(storage, out bool gpuDisabled);
        CefSharpSettings.ConcurrentTaskExecution = true;
        try
        {
            Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: null);
        }
        catch (Exception ex)
        {
            ProgramBoot.ShowFatalStartupError("浏览器内核初始化失败", ex);
            return;
        }
        var provider = ServiceRegistration.AddHaloAgent(storage, null, gpuDisabled);
        // MCP 启动恢复：fire-and-forget，不阻塞窗体构造；内部逐 server try/catch、失败只置该连接 Error。
        var hostBridge = provider.GetRequiredService<Host.Desktop.Bridge.HostBridgeFacade>();
        _ = hostBridge
            .RestoreMcpServersAsync()
            .ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        HaloLogger.App.Warn(
                            "[MCP] 启动恢复失败：" + t.Exception?.GetBaseException().Message
                        );
                    }
                },
                TaskScheduler.Default
            );
        // 插件启动恢复：fire-and-forget，不阻塞窗体构造；内部逐插件 try/catch、异常自吞并记日志。
        var pluginLoader = provider.GetRequiredService<Host.Desktop.Plugins.PluginLoader>();
        _ = pluginLoader
            .DiscoverAndRestoreAsync()
            .ContinueWith(
                t =>
                {
                    if (t.IsFaulted)
                    {
                        HaloLogger.App.Warn(
                            "[Plugin] 启动恢复失败：" + t.Exception?.GetBaseException().Message
                        );
                    }
                },
                TaskScheduler.Default
            );
        try
        {
            Application.Run(new MainForm(provider, storage, gpuDisabled));
        }
        finally
        {
            pluginLoader.Dispose();
            try
            {
                provider.GetRequiredService<Host.Desktop.Plugins.PluginSandbox>().KillAll();
            }
            catch
            {
                // 沙箱清理失败不阻断退出。
            }
            GuardData?.Dispose();
            GuardData = null;
            GuardApp?.Dispose();
            GuardApp = null;
            HaloLogger.App.Info("HaloAgent shutting down gracefully.");
            HaloLogger.Shutdown();
            Cef.Shutdown();
        }
    }
}
