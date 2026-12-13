// @vitest-environment node
/** 插件域 API 契约：camelCase 方法名 + supports 降级 + normalizeBridgePayload 归一 + 错误码透传。 */
import { describe, expect, it, vi } from 'vitest';
import { createPluginApi } from './plugin';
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

describe('plugin API 桥方法名与降级', () => {
  it('四个 P0 方法调用 camelCase 方法名', async () => {
    const t = transport({ reply: { ok: true, data: [] } });
    const api = createPluginApi(t);
    await api.listPlugins();
    await api.getPluginDetail('hello-world');
    await api.setPluginEnabled('hello-world', true);
    await api.uninstallPlugin('hello-world');
    const names = (t.call as ReturnType<typeof vi.fn>).mock.calls.map((c) => c[0]);
    expect(names).toEqual(['listPlugins', 'getPluginDetail', 'setPluginEnabled', 'uninstallPlugin']);
  });

  it('supports=false 时各方法返回 PLUGIN_UNSUPPORTED 且不调 call', async () => {
    const t = transport({ supports: false });
    const api = createPluginApi(t);
    const res = await api.listPlugins();
    expect(res.ok).toBe(false);
    expect(res.code).toBe('PLUGIN_UNSUPPORTED');
    expect(t.call).not.toHaveBeenCalled();
  });

  it('normalizeBridgePayload 把 PascalCase 数据键归一为 camelCase', async () => {
    const t = transport({
      reply: {
        ok: true,
        data: [{ Id: 'a', Name: 'A', ToolCount: 2, CapabilityKinds: ['tools'] }],
      },
    });
    const res = await createPluginApi(t).listPlugins();
    expect(res.ok).toBe(true);
    const item = res.data?.[0] as unknown as Record<string, unknown>;
    expect(item).toHaveProperty('id', 'a');
    expect(item).toHaveProperty('toolCount', 2);
    expect(item).toHaveProperty('capabilityKinds');
  });

  it('native 调用抛错时转结构化失败信封，不抛出', async () => {
    const t = transport({ throw: new Error('boom') });
    const res = await createPluginApi(t).uninstallPlugin('a');
    expect(res.ok).toBe(false);
    expect(res.code).toBe('PLUGIN_UNINSTALL_ERROR');
  });

  it('setPluginEnabled 透传 id 与 enabled 参数', async () => {
    const t = transport({ reply: { ok: true, data: { ok: true } } });
    await createPluginApi(t).setPluginEnabled('hello-world', true);
    expect(t.call).toHaveBeenCalledWith('setPluginEnabled', 'hello-world', true);
  });

  it('invoke/listPluginMethods 调用 camelCase 方法名并透传参数', async () => {
    const t = transport({ reply: { ok: true, data: { value: 1 } } });
    const api = createPluginApi(t);
    await api.listPluginMethods();
    await api.invokePluginMethod('demo.echo', '{"text":"hi"}');
    expect(t.call).toHaveBeenCalledWith('listPluginMethods');
    expect(t.call).toHaveBeenCalledWith('invokePluginMethod', 'demo.echo', '{"text":"hi"}');
  });

  it('invokePluginMethod 在 supports=false 时返回 PLUGIN_UNSUPPORTED 且不调 call', async () => {
    const t = transport({ supports: false });
    const res = await createPluginApi(t).invokePluginMethod('demo.echo', '{}');
    expect(res.ok).toBe(false);
    expect(res.code).toBe('PLUGIN_UNSUPPORTED');
    expect(t.call).not.toHaveBeenCalled();
  });

  it('invokePluginMethod 透传后端错误码', async () => {
    const t = transport({ reply: { ok: false, code: 'PLUGIN_HOST_CRASHED', message: '进程退出' } });
    const res = await createPluginApi(t).invokePluginMethod('demo.echo', '{}');
    expect(res.ok).toBe(false);
    expect(res.code).toBe('PLUGIN_HOST_CRASHED');
  });
});
