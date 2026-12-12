using HaloAgent.Bridge.Contracts;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Plugins;

namespace Host.Desktop.Bridge;

/// <summary>
/// 插件本地安装桥方法：选包 → 预检（权限/命令/依赖）→ 确认 → 安装。
/// 只做参数校验 + 委托 + 错误信封，不放解包与状态逻辑（交 PluginInstaller）。
/// </summary>
public sealed partial class HostBridgeFacade
{
    private PluginInstaller? _pluginInstaller;

    private PluginInstaller PluginInstallerInternal =>
        _pluginInstaller ??= new PluginInstaller(
            PluginLoaderInternal,
            _storageManager.PluginsDirectory
        );

    /// <summary>弹出原生文件对话框选择插件包（目录或 zip），仅返回路径。</summary>
    public async Task<HaloAgent.Bridge.Contracts.BridgeResponse<string?>> SelectPluginPackageDialog(
        string? initialPath = null
    )
    {
        try
        {
            string? selected = await InvokeOnUiThreadAsync<string?>(() =>
                {
                    using var dialog = new OpenFileDialog
                    {
                        Title = "选择插件包（目录请先压缩为 zip）",
                        Filter = "插件包 (*.zip;*.haloplugin)|*.zip;*.haloplugin|所有文件 (*.*)|*.*",
                        CheckFileExists = true,
                        InitialDirectory =
                            !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
                                ? initialPath
                                : _storageManager.PluginsDirectory,
                    };

                    var form = _mainForm;
                    var result = form != null ? dialog.ShowDialog(form) : dialog.ShowDialog();
                    return result == DialogResult.OK ? dialog.FileName : null;
                })
                .ConfigureAwait(false);

            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Success(selected);
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SelectPluginPackageDialog failed", ex);
            return HaloAgent.Bridge.Contracts.BridgeResponse<string?>.Fail(
                "FILE_DIALOG_ERROR",
                ex.Message
            );
        }
    }

    /// <summary>安装前预检：返回权限、命令与依赖提示，供前端二次确认。</summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<PluginInstallPlanDto>> PreviewPluginInstall(
        string sourcePath
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<PluginInstallPlanDto>.Fail(
                        HaloErrorCodes.InvalidArgs,
                        "安装包路径不能为空。"
                    )
                );
            }

            var plan = PluginInstallerInternal.BuildPlan(sourcePath, out string? error);
            return plan == null
                ? Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<PluginInstallPlanDto>.Fail(
                        "PLUGIN_PACKAGE_INVALID",
                        error ?? "安装包不合法。"
                    )
                )
                : Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<PluginInstallPlanDto>.Success(
                        PluginInstaller.ToDto(plan)
                    )
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("PreviewPluginInstall failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<PluginInstallPlanDto>.Fail(
                    "PLUGIN_PACKAGE_INVALID",
                    HaloLogger.MaskSensitiveText(ex.Message)
                )
            );
        }
    }

    /// <summary>执行本地安装（默认停用；启用由用户显式触发）。</summary>
    public Task<HaloAgent.Bridge.Contracts.BridgeResponse<PluginOpResultDto>> InstallPlugin(
        string sourcePath
    )
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return Task.FromResult(
                    HaloAgent.Bridge.Contracts.BridgeResponse<PluginOpResultDto>.Fail(
                        HaloErrorCodes.InvalidArgs,
                        "安装包路径不能为空。"
                    )
                );
            }

            PluginInstallResult result = PluginInstallerInternal.Install(sourcePath);
            return Task.FromResult(
                result.Ok
                    ? HaloAgent.Bridge.Contracts.BridgeResponse<PluginOpResultDto>.Success(
                        new PluginOpResultDto { Ok = true, Message = result.Message, }
                    )
                    : HaloAgent.Bridge.Contracts.BridgeResponse<PluginOpResultDto>.Fail(
                        result.Code ?? "PLUGIN_INSTALL_ERROR",
                        result.Message ?? "插件安装失败。"
                    )
            );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("InstallPlugin failed", ex);
            return Task.FromResult(
                HaloAgent.Bridge.Contracts.BridgeResponse<PluginOpResultDto>.Fail(
                    "PLUGIN_INSTALL_ERROR",
                    HaloLogger.MaskSensitiveText(ex.Message)
                )
            );
        }
    }
}
