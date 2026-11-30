using System.Text.Json;
using Host.Desktop.Core.Models;
using Host.Desktop.Infrastructure.Logging;
using Host.Desktop.Infrastructure.Storage;
using Host.Desktop.Plugins;

namespace Host.Desktop.Bridge;

/// <summary>
/// 插件管理固定桥方法（P0 四个）：全部返回 Task&lt;BridgeResponse&lt;T&gt;&gt;，不放业务逻辑，只做参数校验 + 委托 + 错误信封。
/// 插件方法不是 window.hostBridge 一等公民；通用 invoke 通道留待 P1。不改绑定、不改协议版本。
/// </summary>
public sealed partial class HostBridgeFacade
{
    private PluginLoader? _pluginLoader;

    private PluginLoader PluginLoaderInternal => _pluginLoader ??= BuildDefaultPluginLoader();

    private PluginLoader BuildDefaultPluginLoader()
    {
        var store = new PluginStore(_storageManager.PluginRegistryFilePath);
        var methodRegistry = new PluginMethodRegistry();
        var uiRegistry = new PluginUiRegistry();
        var registrar = new PluginCapabilityRegistrar(ToolRegistryInternal);
        return new PluginLoader(
            store,
            new PluginFileSystem(),
            registrar,
            methodRegistry,
            uiRegistry,
            new TrustedPluginExecutorFactory(),
            new BridgeEventSink(),
            _storageManager.PluginsDirectory
        );
    }

    /// <summary>列出插件（列表项 DTO，状态与工具数来自内存运行态）。</summary>
    public Task<BridgeResponse<List<PluginListItemDto>>> ListPlugins()
    {
        try
        {
            var list = PluginLoaderInternal.ListDtos().ToList();
            return Task.FromResult(BridgeResponse<List<PluginListItemDto>>.Success(list));
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("ListPlugins failed", ex);
            return Task.FromResult(
                BridgeResponse<List<PluginListItemDto>>.Fail("PLUGIN_INVOKE_ERROR", ex.Message)
            );
        }
    }

    /// <summary>插件详情（不含明文/密文，凭据只见掩码）。</summary>
    public Task<BridgeResponse<PluginDetailDto>> GetPluginDetail(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Task.FromResult(
                    BridgeResponse<PluginDetailDto>.Fail("INVALID_ARGS", "插件 id 不能为空。")
                );
            }
            var detail = PluginLoaderInternal.GetDetail(id);
            return detail == null
                ? Task.FromResult(
                    BridgeResponse<PluginDetailDto>.Fail("PLUGIN_NOT_FOUND", $"插件 '{id}' 不存在。")
                )
                : Task.FromResult(BridgeResponse<PluginDetailDto>.Success(detail));
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("GetPluginDetail failed", ex);
            return Task.FromResult(
                BridgeResponse<PluginDetailDto>.Fail("PLUGIN_INVOKE_ERROR", ex.Message)
            );
        }
    }

    /// <summary>启用/停用插件（异步委托 Loader，无同步阻塞）。</summary>
    public async Task<BridgeResponse<PluginOpResultDto>> SetPluginEnabled(string id, bool enabled)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<PluginOpResultDto>.Fail("INVALID_ARGS", "插件 id 不能为空。");
            }
            var loader = PluginLoaderInternal;
            var result = enabled
                ? await loader.EnableAsync(id).ConfigureAwait(false)
                : await loader.DisableAsync(id).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<PluginOpResultDto>.Success(PluginOpResultDto.From(result))
                : BridgeResponse<PluginOpResultDto>.Fail(
                    result.Code ?? "PLUGIN_OP_ERROR",
                    result.Message ?? "插件操作失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("SetPluginEnabled failed", ex);
            return BridgeResponse<PluginOpResultDto>.Fail(
                "PLUGIN_INVOKE_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }

    /// <summary>卸载插件（先撤销能力，再备份目录，最后清注册表项）。</summary>
    public async Task<BridgeResponse<PluginOpResultDto>> UninstallPlugin(string id)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return BridgeResponse<PluginOpResultDto>.Fail("INVALID_ARGS", "插件 id 不能为空。");
            }
            var result = await PluginLoaderInternal.UninstallAsync(id).ConfigureAwait(false);
            return result.Ok
                ? BridgeResponse<PluginOpResultDto>.Success(PluginOpResultDto.From(result))
                : BridgeResponse<PluginOpResultDto>.Fail(
                    result.Code ?? "PLUGIN_UNINSTALL_ERROR",
                    result.Message ?? "插件卸载失败。"
                );
        }
        catch (Exception ex)
        {
            HaloLogger.App.Error("UninstallPlugin failed", ex);
            return BridgeResponse<PluginOpResultDto>.Fail(
                "PLUGIN_UNINSTALL_ERROR",
                HaloLogger.MaskSensitiveText(ex.Message)
            );
        }
    }
}
