import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent } from 'vue';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import naive from 'naive-ui';
import type { OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';

const { bridgeStub, eventBusStub, stateStub, negotiateStub } = vi.hoisted(() => ({
  bridgeStub: {
    scanOrphanWorkspaceHistory: vi.fn(),
    deleteOrphanWorkspaceHistory: vi.fn(),
    snoozeOrphanWorkspaceHistory: vi.fn(),
  },
  eventBusStub: {
    on: vi.fn(() => vi.fn()),
  },
  stateStub: {
    mock: false,
    supported: new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']),
  },
  negotiateStub: vi.fn().mockResolvedValue(undefined),
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => bridgeStub,
    haloEventBus: eventBusStub,
    isBridgeMock: () => stateStub.mock,
    supportsHostBridgeMethod: (method: string) => stateStub.supported.has(method),
  };
});

vi.mock('@shared/bridge/proxy', () => ({ negotiate: () => negotiateStub() }));
vi.mock('@/stores/appearanceStore', () => ({
  useAppearanceStore: () => ({
    settings: {
      themeMode: 'dark',
      themeColor: '#3b82f6',
      fontSize: 13,
      chineseFont: 'Microsoft YaHei UI',
      englishFont: 'Segoe UI',
      monoFont: 'Consolas',
    },
    themeMode: 'dark',
    loadAndApply: vi.fn().mockResolvedValue({}),
    flush: vi.fn().mockResolvedValue(undefined),
  }),
}));
vi.mock('@/stores/systemStore', () => ({
  useSystemStore: () => ({
    themeMode: 'dark',
    systemInfo: { osDescription: 'Windows Desktop' },
    storageConfig: { dataRootPath: 'D:\\HaloAgentData' },
    setupEventListeners: vi.fn(),
    refreshAll: vi.fn().mockResolvedValue(undefined),
  }),
}));
vi.mock('@/stores/configStore', () => ({
  useConfigStore: () => ({
    globalProxySummaryText: 'SYSTEM (系统直连)',
    initialize: vi.fn().mockResolvedValue(undefined),
  }),
}));
vi.mock('@/stores/workspaceStore', () => ({
  useWorkspaceStore: () => ({
    activeSession: null,
    initialize: vi.fn().mockResolvedValue(undefined),
  }),
}));
vi.mock('@/stores/agentConfigStore', () => ({
  useAgentConfigStore: () => ({
    watchStorageChange: vi.fn(),
    loadConfig: vi.fn().mockResolvedValue(undefined),
  }),
}));
vi.mock('@/stores/agentWiring', () => ({ ensureAgentWiring: vi.fn() }));

import App from './App.vue';

const passthrough = defineComponent({ name: 'StubProvider', template: '<div><slot /></div>' });
const settingsDrawerStub = defineComponent({
  name: 'SettingsCenterDrawer',
  props: { show: Boolean, defaultTab: String },
  template: '<div data-testid="settings-drawer-stub" :data-show="String(show)" :data-tab="defaultTab || \'\'"><slot /></div>',
});

function makeItem(workspaceId: string): OrphanWorkspaceHistoryItem {
  return {
    workspaceId,
    databasePath: `D:\\Data\\sessions\\${workspaceId}\\history.db`,
    sizeBytes: 4096,
    detectedAtUtc: '2026-12-25T00:00:00.000Z',
    consecutiveFailureCount: 0,
    forceAlert: false,
  };
}

function scanResponse(items: OrphanWorkspaceHistoryItem[]) {
  return { ok: true, data: { items, snoozes: {}, scannedAtUtc: '2026-12-25T00:00:00.000Z', skippedReason: null } };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

function mountApp() {
  const pinia = createPinia();
  setActivePinia(pinia);
  const veil = document.createElement('div');
  veil.id = 'boot-veil';
  document.body.appendChild(veil);
  const wrapper = mount(App, {
    global: {
      plugins: [naive, pinia],
      stubs: {
        NConfigProvider: passthrough,
        NDialogProvider: passthrough,
        NNotificationProvider: passthrough,
        NMessageProvider: passthrough,
        NSplit: { template: '<div><slot name="1" /><slot name="2" /></div>' },
        WorkspaceSessionSidebar: true,
        WorkbenchTopBar: true,
        WorkbenchView: true,
        SettingsCenterDrawer: settingsDrawerStub,
      },
    },
  });
  return { wrapper, veil };
}

beforeEach(() => {
  vi.clearAllMocks();
  stateStub.mock = false;
  stateStub.supported = new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']);
  bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([]));
});

afterEach(() => {
  document.body.innerHTML = '';
});

describe('状态栏孤儿历史库角标与启动扫描', () => {
  it('角标计数与 alertCount 一致，位于 SessionHash 之前，点击跳转存储设置页', async () => {
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')]));
    const { wrapper } = mountApp();
    await flushPromises();

    const badge = wrapper.find('[data-testid="orphan-history-badge"]');
    expect(badge.exists()).toBe(true);
    expect(badge.text()).toContain('孤儿历史库 2');
    const footerHtml = wrapper.find('footer').html();
    expect(footerHtml.indexOf('orphan-history-badge')).toBeLessThan(footerHtml.indexOf('SessionHash'));

    await badge.trigger('click');
    await flushPromises();
    const drawer = wrapper.find('[data-testid="settings-drawer-stub"]');
    expect(drawer.attributes('data-show')).toBe('true');
    expect(drawer.attributes('data-tab')).toBe('storage');
  });

  it('启动扫描不在 await Promise.all 链路内，扫描挂起不延迟撤 veil', async () => {
    const pending = deferred<ReturnType<typeof scanResponse>>();
    bridgeStub.scanOrphanWorkspaceHistory.mockReturnValue(pending.promise);
    const { wrapper } = mountApp();
    await flushPromises();

    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(1);
    await vi.waitFor(
      () => {
        const veil = document.getElementById('boot-veil');
        expect(!veil || veil.classList.contains('is-leaving')).toBe(true);
      },
      { timeout: 3000 }
    );
    expect(wrapper.find('[data-testid="orphan-history-badge"]').exists()).toBe(false);

    pending.resolve(scanResponse([makeItem('ws_cccccccccc')]));
    await flushPromises();
    expect(wrapper.find('[data-testid="orphan-history-badge"]').text()).toContain('孤儿历史库 1');
  });

  it('idle / unsupported / failed / Mock / 零告警时不渲染角标', async () => {
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([]));
    const empty = mountApp();
    await flushPromises();
    expect(empty.wrapper.find('[data-testid="orphan-history-badge"]').exists()).toBe(false);
    empty.wrapper.unmount();

    bridgeStub.scanOrphanWorkspaceHistory.mockClear();
    stateStub.supported.clear();
    const unsupported = mountApp();
    await flushPromises();
    expect(unsupported.wrapper.find('[data-testid="orphan-history-badge"]').exists()).toBe(false);
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();
    unsupported.wrapper.unmount();

    stateStub.supported = new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']);
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue({ ok: false, code: 'SCAN_FAILED', message: '扫描失败' });
    const failed = mountApp();
    await flushPromises();
    expect(failed.wrapper.find('[data-testid="orphan-history-badge"]').exists()).toBe(false);
    failed.wrapper.unmount();

    bridgeStub.scanOrphanWorkspaceHistory.mockClear();
    stateStub.mock = true;
    const mocked = mountApp();
    await flushPromises();
    expect(mocked.wrapper.find('[data-testid="orphan-history-badge"]').exists()).toBe(false);
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();
    mocked.wrapper.unmount();
  });
});
