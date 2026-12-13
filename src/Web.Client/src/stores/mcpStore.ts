import { defineStore } from 'pinia';
import { ref } from 'vue';
import { getHostBridge, haloEventBus, type McpServerListItem, type McpServerDetail, type McpToolView } from '@shared/bridge/hostBridge';

export const useMcpStore = defineStore('mcp', () => {
  const servers = ref<McpServerListItem[]>([]);
  const detail = ref<McpServerDetail | null>(null);
  const tools = ref<McpToolView[]>([]);
  const loading = ref(false);
  const lastError = ref<string | null>(null);

  let busOff: Array<() => void> = [];
  let busAttached = false;

  async function reload(): Promise<void> {
    loading.value = true;
    lastError.value = null;
    try {
      const bridge = getHostBridge();
      const res = await bridge.listMcpServers();
      if (res.ok && res.data) {
        servers.value = [...res.data].sort((a, b) => a.id.localeCompare(b.id));
      } else {
        lastError.value = res.message || res.code || '加载 MCP 服务器失败';
      }
    } catch (err) {
      lastError.value = String(err);
    } finally {
      loading.value = false;
    }
  }

  async function openDetail(id: string): Promise<void> {
    try {
      const bridge = getHostBridge();
      const res = await bridge.getMcpServerDetail(id);
      if (res.ok && res.data) {
        detail.value = res.data;
      } else {
        lastError.value = res.message || res.code || '获取 MCP 服务器详情失败';
      }
    } catch (err) {
      lastError.value = String(err);
    }
  }

  function closeDetail(): void {
    detail.value = null;
    tools.value = [];
  }

  async function loadTools(id: string): Promise<void> {
    tools.value = [];
    try {
      const bridge = getHostBridge();
      const res = await bridge.listMcpTools(id);
      if (res.ok && res.data) {
        tools.value = [...res.data].sort((a, b) => a.externalName.localeCompare(b.externalName));
      } else {
        lastError.value = res.message || res.code || '加载 MCP 工具失败';
      }
    } catch (err) {
      lastError.value = String(err);
    }
  }

  async function toggleEnabled(id: string, enabled: boolean): Promise<{ ok: boolean; message?: string }> {
    const prev = servers.value.find((s) => s.id === id)?.enabled;
    const target = servers.value.find((s) => s.id === id);
    if (target) target.enabled = enabled;
    try {
      const bridge = getHostBridge();
      const res = await bridge.setMcpServerEnabled(id, enabled);
      if (res.ok && res.data) {
        await reload();
        return { ok: true, message: res.data.message };
      }
      if (target && prev !== undefined) target.enabled = prev;
      return { ok: false, message: res.message || res.code || '设置 MCP 服务器状态失败' };
    } catch (err) {
      if (target && prev !== undefined) target.enabled = prev;
      return { ok: false, message: String(err) };
    }
  }

  async function save(config: McpServerDetail, secrets?: Record<string, string>): Promise<{ ok: boolean; message?: string }> {
    try {
      const bridge = getHostBridge();
      const payload = JSON.stringify({ ...config, secrets: secrets ?? {} });
      const res = await bridge.upsertMcpServer(payload);
      if (res.ok && res.data) {
        await reload();
        return { ok: true, message: res.data.message };
      }
      return { ok: false, message: res.message || res.code || '保存 MCP 服务器失败' };
    } catch (err) {
      return { ok: false, message: String(err) };
    }
  }

  async function remove(id: string): Promise<{ ok: boolean; message?: string }> {
    try {
      const bridge = getHostBridge();
      const res = await bridge.removeMcpServer(id);
      if (res.ok && res.data) {
        if (detail.value?.id === id) closeDetail();
        await reload();
        return { ok: true, message: res.data.message };
      }
      return { ok: false, message: res.message || res.code || '删除 MCP 服务器失败' };
    } catch (err) {
      return { ok: false, message: String(err) };
    }
  }

  async function refresh(id: string): Promise<{ ok: boolean; message?: string }> {
    try {
      const bridge = getHostBridge();
      const res = await bridge.refreshMcpServer(id);
      if (res.ok && res.data) {
        await reload();
        return { ok: true, message: res.data.message };
      }
      return { ok: false, message: res.message || res.code || '刷新 MCP 服务器失败' };
    } catch (err) {
      return { ok: false, message: String(err) };
    }
  }

  function attachBus(): void {
    if (busAttached) return;
    busAttached = true;
    busOff = [
      haloEventBus.on('config:mcp-changed', () => {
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
    servers,
    detail,
    tools,
    loading,
    lastError,
    reload,
    openDetail,
    closeDetail,
    loadTools,
    toggleEnabled,
    save,
    remove,
    refresh,
    attachBus,
    detachBus,
  };
});
