// @vitest-environment node
/** MCP 域 API 契约：camelCase 方法名 + supports 降级 + normalizeBridgePayload 归一 + 错误码透传。 */
import { describe, expect, it, vi } from 'vitest';
import { createMcpApi } from './mcp';
import type { BridgeTransport } from '../transport/transport';

function transport(opts: { reply?: unknown; supports?: boolean; throw?: Error } = {}): BridgeTransport {
  const call = vi.fn(async () => {
    if (opts.throw) throw opts.throw;
    return opts.reply ?? { ok: true, data: [] };
  });
  return {
    call: call as unknown as BridgeTransport['call'],
    supports: () => opts.supports ?? true,
    version: async () => 2,
  };
}

describe('MCP API 桥方法名与降级', () => {
  it('七个方法调用 camelCase 方法名', async () => {
    const t = transport({ reply: { ok: true, data: [] } });
    const api = createMcpApi(t);
    await api.listMcpServers();
    await api.getMcpServerDetail('a');
    await api.upsertMcpServer('{}');
    await api.removeMcpServer('a');
    await api.setMcpServerEnabled('a', true);
    await api.listMcpTools('a');
    await api.refreshMcpServer('a');
    const names = (t.call as ReturnType<typeof vi.fn>).mock.calls.map((c) => c[0]);
    expect(names).toEqual([
      'listMcpServers',
      'getMcpServerDetail',
      'upsertMcpServer',
      'removeMcpServer',
      'setMcpServerEnabled',
      'listMcpTools',
      'refreshMcpServer',
    ]);
  });

  it('supports=false 时返回 MCP_UNSUPPORTED 且不调 call', async () => {
    const t = transport({ supports: false });
    const api = createMcpApi(t);
    const res = await api.listMcpServers();
    expect(res.ok).toBe(false);
    expect(res.code).toBe('MCP_UNSUPPORTED');
    expect(t.call).not.toHaveBeenCalled();
  });

  it('normalizeBridgePayload 把 PascalCase 数据键归一为 camelCase', async () => {
    const t = transport({
      reply: {
        ok: true,
        data: [{ Id: 'a', Name: 'A', ToolCount: 2, Transport: 'stdio', Status: 'connected' }],
      },
    });
    const res = await createMcpApi(t).listMcpServers();
    expect(res.ok).toBe(true);
    const item = res.data?.[0] as unknown as Record<string, unknown>;
    expect(item).toHaveProperty('id', 'a');
    expect(item).toHaveProperty('toolCount', 2);
    expect(item).toHaveProperty('transport', 'stdio');
  });

  it('native 调用抛错时转结构化失败信封，不抛出', async () => {
    const t = transport({ throw: new Error('boom') });
    const res = await createMcpApi(t).listMcpServers();
    expect(res.ok).toBe(false);
    expect(res.code).toBe('MCP_INVOKE_ERROR');
  });
});
