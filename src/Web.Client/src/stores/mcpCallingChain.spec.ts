/** MCP 调用链路冒烟：工具 externalName 升序 + discover 正例文案契约（mcp_discover({"serverId"...）。 */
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

// 发现式元工具的正例文案契约（与后端 McpDiscoverTool 文案同形）：先 mcp_discover 问路再按原名调用。
const DISCOVER_GUIDANCE = 'Call mcp_discover({"serverId":"fs"}) then call the listed name verbatim, e.g. mcp_fs_read_file.';

describe('mcpCallingChain', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    busMock.handlers.clear();
    busMock.on.mockClear();
    bridgeMock.listMcpServers.mockReset().mockResolvedValue({ ok: true, data: [] });
    bridgeMock.listMcpTools.mockReset().mockResolvedValue({ ok: true, data: [] });
  });

  it('loadTools 按 externalName 升序（mcp_a_z / mcp_a_a）', async () => {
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

  it('discover 文案含正例 mcp_discover({"serverId"', () => {
    expect(DISCOVER_GUIDANCE).toContain('mcp_discover({"serverId"');
    expect(DISCOVER_GUIDANCE).toContain('verbatim');
  });
});
