import { defineStore } from 'pinia';
import { ref, computed } from 'vue';
import { getHostBridge, haloEventBus, type PluginListItem, type PluginDetail, type PluginInstallPlan } from '@shared/bridge/hostBridge';
import { pluginErrorMessage } from '@shared/bridge/protocol/errors';

export const usePluginStore = defineStore('plugin', () => {
  const plugins = ref<PluginListItem[]>([]);
  const detail = ref<PluginDetail | null>(null);
  const loading = ref(false);
  const error = ref<string | null>(null);
  const detailLoading = ref(false);
  const installPlan = ref<PluginInstallPlan | null>(null);
  const installing = ref(false);
  /** 待安装包的真实来源路径（由选包对话框回填，安装时原样透传后端）。 */
  const pendingSourcePath = ref('');

  let busOff: Array<() => void> = [];
  let busAttached = false;

  const sorted = computed<PluginListItem[]>(() => [...plugins.value].sort((a, b) => a.id.localeCompare(b.id)));

  const enabledCount = computed(() => plugins.value.filter((p) => p.enabled).length);

  async function reload(): Promise<void> {
    loading.value = true;
    error.value = null;
    try {
      const bridge = getHostBridge();
      const res = await bridge.listPlugins();
      if (res.ok && res.data) {
        plugins.value = [...res.data];
      } else {
        error.value = res.message || (res.code ? pluginErrorMessage(res.code) : '加载插件列表失败');
      }
    } catch (err) {
      error.value = String(err);
    } finally {
      loading.value = false;
    }
  }

  async function openDetail(id: string): Promise<void> {
    detailLoading.value = true;
    try {
      const bridge = getHostBridge();
      const res = await bridge.getPluginDetail(id);
      if (res.ok && res.data) {
        detail.value = res.data;
      } else {
        error.value = res.message || (res.code ? pluginErrorMessage(res.code) : '加载插件详情失败');
      }
    } catch (err) {
      error.value = String(err);
    } finally {
      detailLoading.value = false;
    }
  }

  function closeDetail(): void {
    detail.value = null;
  }

  /** 乐观更新 + 失败回滚（仿 skillMemoryStore）。 */
  async function toggleEnabled(id: string, enabled: boolean): Promise<{ ok: boolean; message?: string }> {
    const item = plugins.value.find((p) => p.id === id);
    const prev = item?.enabled;
    if (item) item.enabled = enabled;
    try {
      const bridge = getHostBridge();
      const res = await bridge.setPluginEnabled(id, enabled);
      const op = res.data;
      if (res.ok && op?.ok) {
        return { ok: true, message: op.message };
      }
      if (item && prev !== undefined) item.enabled = prev;
      const code = res.code || op?.code;
      return { ok: false, message: op?.message || (code ? pluginErrorMessage(code) : '开关失败') };
    } catch (err) {
      if (item && prev !== undefined) item.enabled = prev;
      return { ok: false, message: String(err) };
    }
  }

  async function uninstall(id: string): Promise<{ ok: boolean; message?: string }> {
    try {
      const bridge = getHostBridge();
      const res = await bridge.uninstallPlugin(id);
      const op = res.data;
      if (res.ok && op?.ok) {
        if (detail.value?.summary.id === id) detail.value = null;
        await reload();
        return { ok: true, message: op.message };
      }
      const code = res.code || op?.code;
      return { ok: false, message: op?.message || (code ? pluginErrorMessage(code) : '卸载失败') };
    } catch (err) {
      return { ok: false, message: String(err) };
    }
  }

  /** 选择插件包：弹原生对话框 → 预检 → 返回待确认的安装计划。 */
  async function pickInstallPackage(): Promise<{ ok: boolean; message?: string }> {
    installPlan.value = null;
    pendingSourcePath.value = '';
    try {
      const bridge = getHostBridge();
      const picked = await bridge.selectPluginPackageDialog('');
      if (!picked.ok) {
        const code = picked.code;
        return { ok: false, message: picked.message || (code ? pluginErrorMessage(code) : '选择插件包失败') };
      }
      if (!picked.data) return { ok: false, message: '已取消选择' };

      const preview = await bridge.previewPluginInstall(picked.data);
      if (!preview.ok || !preview.data) {
        const code = preview.code;
        return { ok: false, message: preview.message || (code ? pluginErrorMessage(code) : '插件包预检失败') };
      }
      pendingSourcePath.value = picked.data;
      installPlan.value = preview.data;
      return { ok: true };
    } catch (err) {
      return { ok: false, message: String(err) };
    }
  }

  function clearInstallPlan(): void {
    installPlan.value = null;
    pendingSourcePath.value = '';
  }

  /** 确认安装：安装成功后刷新列表（新插件默认停用）。 */
  async function confirmInstall(): Promise<{ ok: boolean; message?: string }> {
    const sourcePath = pendingSourcePath.value;
    if (!installPlan.value || !sourcePath) return { ok: false, message: '没有待安装的插件包' };
    installing.value = true;
    try {
      const res = await getHostBridge().installPlugin(sourcePath);
      const op = res.data;
      if (res.ok && op?.ok) {
        installPlan.value = null;
        pendingSourcePath.value = '';
        await reload();
        return { ok: true, message: op.message };
      }
      const code = res.code || op?.code;
      return { ok: false, message: op?.message || (code ? pluginErrorMessage(code) : '安装失败') };
    } catch (err) {
      return { ok: false, message: String(err) };
    } finally {
      installing.value = false;
    }
  }

  function attachBus(): void {
    if (busAttached) return;
    busAttached = true;
    busOff = [
      haloEventBus.on('config:plugins-changed', () => {
        void reload();
      }),
      haloEventBus.on('storage:changed', () => {
        void reload();
      }),
    ];
  }

  function detachBus(): void {
    busAttached = false;
    for (const off of busOff) {
      try {
        off();
      } catch {
        /* ignore */
      }
    }
    busOff = [];
  }

  return {
    plugins,
    sorted,
    enabledCount,
    detail,
    loading,
    detailLoading,
    error,
    reload,
    openDetail,
    closeDetail,
    toggleEnabled,
    uninstall,
    installPlan,
    installing,
    pickInstallPackage,
    clearInstallPlan,
    confirmInstall,
    attachBus,
    detachBus,
  };
});
