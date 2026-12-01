/** MCP Store：列表排序、事件订阅刷新、toggle 失败回滚、工具排序、退订。 */
import { describe, expect, it, beforeEach, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

const { bridgeMock, busMock } = vi.hoisted(() => ({
  bridgeMock: {
    listMcpServers: vi.fn(),
    getMcpServerDetail: vi.fn(),
    upsertMcpServer: vi.fn(),
    removeMcpServer: vi.fn(),
    setMcpServerEnabled: vi.fn(),
    listMcpTools: vi.fn(),
    refreshMcpServer: vi.fn(),
  },
  busMock: {
    handlers: new Map<string, Array<() => void>>(),
    on: vi.fn((type: string, handler: () => void) => {
      const list = busMock.handlers.get(type) ?? [];
      list.push(handler);
      busMock.handlers.set(type, list);
      return () => {
        const arr = busMock.handlers.get(type) ?? [];
        const i = arr.indexOf(handler);
        if (i >= 0) arr.splice(i, 1);
      };
    }),
  },
}));

vi.mock('@shared/bridge/hostBridge', () => ({
  getHostBridge: () => bridgeMock,
  haloEventBus: busMock,
}));

import { useMcpStore } from './mcpStore';

const server = (id: string, enabled = true) => ({
  id,
  name: id.toUpperCase(),
  enabled,
  transport: 'stdio' as const,
  status: 'disconnected' as const,
  toolCount: 0,
});

describe('mcpStore', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    busMock.handlers.clear();
    busMock.on.mockClear();
    bridgeMock.listMcpServers.mockReset().mockResolvedValue({ ok: true, data: [server('b'), server('a')] });
    bridgeMock.getMcpServerDetail.mockReset();
    bridgeMock.upsertMcpServer.mockReset();
    bridgeMock.removeMcpServer.mockReset();
    bridgeMock.setMcpServerEnabled.mockReset();
    bridgeMock.listMcpTools.mockReset().mockResolvedValue({ ok: true, data: [] });
    bridgeMock.refreshMcpServer.mockReset();
  });

  it('reload 按 id 升序', async () => {
    const store = useMcpStore();
    await store.reload();
    expect(store.servers.map((s) => s.id)).toEqual(['a', 'b']);
  });

  it('config:mcp-changed 触发 reload', async () => {
    const store = useMcpStore();
    store.attachBus();
    expect(busMock.on).toHaveBeenCalledWith('config:mcp-changed', expect.any(Function));
    bridgeMock.listMcpServers.mockResolvedValue({ ok: true, data: [server('c')] });
    const handler = busMock.handlers.get('config:mcp-changed')?.[0];
    handler?.();
    await Promise.resolve();
    await Promise.resolve();
    expect(store.servers.map((s) => s.id)).toEqual(['c']);
  });

  it('toggle 失败回滚原状态', async () => {
    const store = useMcpStore();
    await store.reload();
    bridgeMock.setMcpServerEnabled.mockResolvedValue({ ok: false, code: 'MCP_CONNECT_ERROR', message: '连接失败' });
    const r = await store.toggleEnabled('a', false);
    expect(r.ok).toBe(false);
    expect(store.servers.find((s) => s.id === 'a')?.enabled).toBe(true);
  });

  it('loadTools 按 externalName 升序', async () => {
    const store = useMcpStore();
    bridgeMock.listMcpTools.mockResolvedValue({
      ok: true,
      data: [
        { externalName: 'mcp_a_z', remoteName: 'z', description: '' },
        { externalName: 'mcp_a_a', remoteName: 'a', description: '' },
      ],
    });
    await store.loadTools('a');
    expect(store.tools.map((t) => t.externalName)).toEqual(['mcp_a_a', 'mcp_a_z']);
  });

  it('detachBus 退订所有 handler', async () => {
    const store = useMcpStore();
    store.attachBus();
    store.detachBus();
    expect(busMock.handlers.get('config:mcp-changed')?.length ?? 0).toBe(0);
    expect(busMock.handlers.get('storage:changed')?.length ?? 0).toBe(0);
  });
});
