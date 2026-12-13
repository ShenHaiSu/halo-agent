/** 插件 Store：列表排序、事件订阅刷新、toggle 失败回滚、卸载刷新、退订。 */
import { describe, expect, it, beforeEach, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

const { bridgeMock, busMock } = vi.hoisted(() => ({
  bridgeMock: {
    listPlugins: vi.fn(),
    getPluginDetail: vi.fn(),
    setPluginEnabled: vi.fn(),
    uninstallPlugin: vi.fn(),
    selectPluginPackageDialog: vi.fn(),
    previewPluginInstall: vi.fn(),
    installPlugin: vi.fn(),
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

import { usePluginStore } from './pluginStore';

const item = (id: string, enabled = false) => ({
  id,
  name: id.toUpperCase(),
  version: '0.1.0',
  status: enabled ? 'enabled' : 'disabled',
  enabled,
  kind: 'trusted',
  capabilityKinds: ['tools'],
  permissions: [],
  toolCount: 1,
});

describe('pluginStore', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    busMock.handlers.clear();
    busMock.on.mockClear();
    bridgeMock.listPlugins.mockReset().mockResolvedValue({ ok: true, data: [item('b'), item('a')] });
    bridgeMock.getPluginDetail.mockReset();
    bridgeMock.setPluginEnabled.mockReset().mockResolvedValue({ ok: true, data: { ok: true } });
    bridgeMock.uninstallPlugin.mockReset().mockResolvedValue({ ok: true, data: { ok: true } });
    bridgeMock.selectPluginPackageDialog.mockReset().mockResolvedValue({ ok: true, data: '' });
    bridgeMock.previewPluginInstall.mockReset().mockResolvedValue({ ok: false, code: 'PLUGIN_UNSUPPORTED' });
    bridgeMock.installPlugin.mockReset().mockResolvedValue({ ok: true, data: { ok: true } });
  });
  it('reload 保留原序，sorted 计算属性按 id 升序', async () => {
    const store = usePluginStore();
    await store.reload();
    // plugins 保留原始顺序，sorted 计算属性负责升序展示。
    expect(store.plugins.map((p) => p.id)).toEqual(['b', 'a']);
    expect(store.sorted.map((p) => p.id)).toEqual(['a', 'b']);
    expect(store.enabledCount).toBe(0);
  });

  it('config:plugins-changed 触发 reload，detachBus 后退订', async () => {
    const store = usePluginStore();
    store.attachBus();
    expect(busMock.handlers.has('config:plugins-changed')).toBe(true);
    bridgeMock.listPlugins.mockClear();
    busMock.handlers.get('config:plugins-changed')?.forEach((h) => h());
    await vi.waitFor(() => expect(bridgeMock.listPlugins).toHaveBeenCalled());
    store.detachBus();
    expect(busMock.handlers.get('config:plugins-changed')?.length ?? 0).toBe(0);
  });

  it('toggleEnabled 成功时乐观更新保留', async () => {
    const store = usePluginStore();
    await store.reload();
    const r = await store.toggleEnabled('a', true);
    expect(r.ok).toBe(true);
    expect(store.plugins.find((p) => p.id === 'a')?.enabled).toBe(true);
  });

  it('toggleEnabled 失败时回滚到原值', async () => {
    bridgeMock.setPluginEnabled.mockResolvedValueOnce({ ok: false, code: 'PLUGIN_ENABLE_ERROR', message: '失败' });
    const store = usePluginStore();
    await store.reload();
    const r = await store.toggleEnabled('a', true);
    expect(r.ok).toBe(false);
    expect(store.plugins.find((p) => p.id === 'a')?.enabled).toBe(false);
  });

  it('uninstall 成功后刷新列表', async () => {
    const store = usePluginStore();
    await store.reload();
    bridgeMock.uninstallPlugin.mockResolvedValue({ ok: true, data: { ok: true } });
    bridgeMock.listPlugins.mockResolvedValueOnce({ ok: true, data: [item('b')] });
    const r = await store.uninstall('a');
    expect(r.ok).toBe(true);
    await vi.waitFor(() => expect(store.plugins.map((p) => p.id)).toEqual(['b']));
  });

  it('pickInstallPackage 取消选包时不产生安装计划', async () => {
    const store = usePluginStore();
    const r = await store.pickInstallPackage();
    expect(r.ok).toBe(false);
    expect(r.message).toBe('已取消选择');
    expect(store.installPlan).toBeNull();
  });

  it('pickInstallPackage 预检成功后回填安装计划与来源路径', async () => {
    bridgeMock.selectPluginPackageDialog.mockResolvedValue({ ok: true, data: 'C:\\pkg\\demo.zip' });
    bridgeMock.previewPluginInstall.mockResolvedValue({
      ok: true,
      data: {
        id: 'demo',
        name: 'Demo',
        version: '0.1.0',
        kind: 'trusted',
        permissions: [],
        capabilityKinds: ['tools'],
        commands: [],
        warnings: [],
        requiresConfirmation: false,
      },
    });
    const store = usePluginStore();

    const r = await store.pickInstallPackage();

    expect(r.ok).toBe(true);
    expect(store.installPlan?.id).toBe('demo');
    expect(bridgeMock.previewPluginInstall).toHaveBeenCalledWith('C:\\pkg\\demo.zip');
  });

  it('confirmInstall 透传来源路径并在成功后刷新列表', async () => {
    bridgeMock.selectPluginPackageDialog.mockResolvedValue({ ok: true, data: 'C:\\pkg\\demo.zip' });
    bridgeMock.previewPluginInstall.mockResolvedValue({
      ok: true,
      data: {
        id: 'demo',
        name: 'Demo',
        version: '0.1.0',
        kind: 'trusted',
        permissions: [],
        capabilityKinds: ['tools'],
        commands: [],
        warnings: [],
        requiresConfirmation: false,
      },
    });
    bridgeMock.listPlugins.mockResolvedValue({ ok: true, data: [item('demo')] });
    const store = usePluginStore();
    await store.pickInstallPackage();

    const r = await store.confirmInstall();

    expect(r.ok).toBe(true);
    expect(bridgeMock.installPlugin).toHaveBeenCalledWith('C:\\pkg\\demo.zip');
    expect(store.installPlan).toBeNull();
    await vi.waitFor(() => expect(store.plugins.map((p) => p.id)).toEqual(['demo']));
  });

  it('confirmInstall 后端失败时保留安装计划供重试', async () => {
    bridgeMock.selectPluginPackageDialog.mockResolvedValue({ ok: true, data: 'C:\\pkg\\demo.zip' });
    bridgeMock.previewPluginInstall.mockResolvedValue({
      ok: true,
      data: {
        id: 'demo',
        name: 'Demo',
        version: '0.1.0',
        kind: 'trusted',
        permissions: [],
        capabilityKinds: ['tools'],
        commands: [],
        warnings: [],
        requiresConfirmation: false,
      },
    });
    bridgeMock.installPlugin.mockResolvedValue({ ok: false, code: 'PLUGIN_ALREADY_INSTALLED', message: '已安装' });
    const store = usePluginStore();
    await store.pickInstallPackage();

    const r = await store.confirmInstall();

    expect(r.ok).toBe(false);
    expect(store.installPlan?.id).toBe('demo');
  });
});
