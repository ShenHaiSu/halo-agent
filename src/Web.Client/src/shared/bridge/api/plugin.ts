/** 插件域 API：薄封装 t.call + supports 降级 + normalizeBridgePayload camel 归一。 */
import type { BridgeTransport } from '../transport/transport';
import type {
  BridgeResponse,
  HostBridgeApi,
  PluginDetail,
  PluginInstallPlan,
  PluginListItem,
  PluginMethodView,
  PluginOpResult,
} from '../protocol/types';
import { normalizeBridgePayload } from './normalize';

type PluginMethods =
  | 'listPlugins'
  | 'getPluginDetail'
  | 'setPluginEnabled'
  | 'uninstallPlugin'
  | 'listPluginMethods'
  | 'invokePluginMethod'
  | 'selectPluginPackageDialog'
  | 'previewPluginInstall'
  | 'installPlugin';

function unsupported<T>(code: string, message: string): BridgeResponse<T> {
  return { ok: false, code, message };
}

export function createPluginApi(t: BridgeTransport): Pick<HostBridgeApi, PluginMethods> {
  return {
    async listPlugins() {
      if (!t.supports('listPlugins')) {
        return unsupported<PluginListItem[]>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginListItem[]>>(await t.call('listPlugins'));
      } catch (e) {
        return unsupported<PluginListItem[]>('PLUGIN_INVOKE_ERROR', (e as Error)?.message ?? '列出插件失败');
      }
    },
    async getPluginDetail(id: string) {
      if (!t.supports('getPluginDetail')) {
        return unsupported<PluginDetail>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件详情');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginDetail>>(await t.call('getPluginDetail', id ?? ''));
      } catch (e) {
        return unsupported<PluginDetail>('PLUGIN_INVOKE_ERROR', (e as Error)?.message ?? '获取插件详情失败');
      }
    },
    async setPluginEnabled(id: string, enabled: boolean) {
      if (!t.supports('setPluginEnabled')) {
        return unsupported<PluginOpResult>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件开关');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginOpResult>>(await t.call('setPluginEnabled', id ?? '', !!enabled));
      } catch (e) {
        return unsupported<PluginOpResult>('PLUGIN_INVOKE_ERROR', (e as Error)?.message ?? '设置插件状态失败');
      }
    },
    async uninstallPlugin(id: string) {
      if (!t.supports('uninstallPlugin')) {
        return unsupported<PluginOpResult>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件卸载');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginOpResult>>(await t.call('uninstallPlugin', id ?? ''));
      } catch (e) {
        return unsupported<PluginOpResult>('PLUGIN_UNINSTALL_ERROR', (e as Error)?.message ?? '卸载插件失败');
      }
    },
    async listPluginMethods() {
      if (!t.supports('listPluginMethods')) {
        return unsupported<PluginMethodView[]>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件方法探测');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginMethodView[]>>(await t.call('listPluginMethods'));
      } catch (e) {
        return unsupported<PluginMethodView[]>('PLUGIN_INVOKE_ERROR', (e as Error)?.message ?? '列出插件方法失败');
      }
    },
    async invokePluginMethod(method: string, argsJson: string) {
      if (!t.supports('invokePluginMethod')) {
        return unsupported<unknown>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件桥方法');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<unknown>>(await t.call('invokePluginMethod', method ?? '', argsJson ?? '{}'));
      } catch (e) {
        return unsupported<unknown>('PLUGIN_INVOKE_ERROR', (e as Error)?.message ?? '调用插件方法失败');
      }
    },
    async selectPluginPackageDialog(initialPath?: string) {
      if (!t.supports('selectPluginPackageDialog')) {
        return unsupported<string | null>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件安装');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<string | null>>(await t.call('selectPluginPackageDialog', initialPath ?? ''));
      } catch (e) {
        return unsupported<string | null>('PLUGIN_INSTALL_ERROR', (e as Error)?.message ?? '选择插件包失败');
      }
    },
    async previewPluginInstall(sourcePath: string) {
      if (!t.supports('previewPluginInstall')) {
        return unsupported<PluginInstallPlan>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件安装');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginInstallPlan>>(await t.call('previewPluginInstall', sourcePath ?? ''));
      } catch (e) {
        return unsupported<PluginInstallPlan>('PLUGIN_PACKAGE_INVALID', (e as Error)?.message ?? '插件包预检失败');
      }
    },
    async installPlugin(sourcePath: string) {
      if (!t.supports('installPlugin')) {
        return unsupported<PluginOpResult>('PLUGIN_UNSUPPORTED', '当前宿主不支持插件安装');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<PluginOpResult>>(await t.call('installPlugin', sourcePath ?? ''));
      } catch (e) {
        return unsupported<PluginOpResult>('PLUGIN_INSTALL_ERROR', (e as Error)?.message ?? '插件安装失败');
      }
    },
  };
}
