import { beforeEach, describe, expect, it, vi } from 'vitest';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import naive from 'naive-ui';
import type { OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';

const { bridgeStub, eventBusStub, messageStub, dialogStub, copyStub, stateStub } = vi.hoisted(() => ({
  bridgeStub: {
    scanOrphanWorkspaceHistory: vi.fn(),
    deleteOrphanWorkspaceHistory: vi.fn(),
    snoozeOrphanWorkspaceHistory: vi.fn(),
  },
  eventBusStub: {
    on: vi.fn(() => vi.fn()),
  },
  messageStub: {
    success: vi.fn(),
    error: vi.fn(),
    info: vi.fn(),
    warning: vi.fn(),
  },
  dialogStub: {
    warning: vi.fn(),
  },
  copyStub: vi.fn(),
  stateStub: {
    mock: false,
    supported: new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']),
  },
}));

vi.mock('naive-ui', async (importOriginal) => {
  const actual = await importOriginal<typeof import('naive-ui')>();
  return {
    ...actual,
    useMessage: () => messageStub,
    useDialog: () => dialogStub,
  };
});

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

vi.mock('@features/session/utils/historyAnchor', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@features/session/utils/historyAnchor')>();
  return {
    ...actual,
    copyTextToClipboard: copyStub,
  };
});

import OrphanHistoryPanel from './OrphanHistoryPanel.vue';
import { useWorkspaceHealthStore } from '@/stores/workspaceHealthStore';

function futureUtc(days: number): string {
  return new Date(Date.now() + days * 86_400_000).toISOString();
}

function makeItem(workspaceId: string, overrides: Partial<OrphanWorkspaceHistoryItem> = {}): OrphanWorkspaceHistoryItem {
  return {
    workspaceId,
    databasePath: `D:\\Data\\sessions\\${workspaceId}\\history.db`,
    sizeBytes: 2 * 1024 * 1024,
    detectedAtUtc: '2026-12-25T00:00:00.000Z',
    consecutiveFailureCount: 0,
    forceAlert: false,
    ...overrides,
  };
}

function scanResponse(items: OrphanWorkspaceHistoryItem[], snoozes: Record<string, { snoozedUntilUtc: string; days: number }> = {}) {
  return { ok: true, data: { items, snoozes, scannedAtUtc: '2026-12-25T00:00:00.000Z', skippedReason: null } };
}

function deleteOk(id: string) {
  return {
    ok: true,
    data: {
      deleted: true,
      alreadyAbsent: false,
      workspaceId: id,
      failedPaths: [],
      consecutiveFailureCount: 0,
      forceAlert: false,
      errorCode: null,
      message: null,
    },
  };
}

async function mountWith(items: OrphanWorkspaceHistoryItem[], snoozes: Record<string, { snoozedUntilUtc: string; days: number }> = {}) {
  bridgeStub.scanOrphanWorkspaceHistory.mockReset().mockResolvedValue(scanResponse([]));
  bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValueOnce(scanResponse(items, snoozes));
  const pinia = createPinia();
  setActivePinia(pinia);
  await useWorkspaceHealthStore().scan();
  const wrapper = mount(OrphanHistoryPanel, { global: { plugins: [naive, pinia] } });
  await flushPromises();
  return wrapper;
}

beforeEach(() => {
  vi.resetAllMocks();
  stateStub.mock = false;
  stateStub.supported = new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']);
  bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([]));
  bridgeStub.deleteOrphanWorkspaceHistory.mockResolvedValue(deleteOk('ws_0123456789'));
  bridgeStub.snoozeOrphanWorkspaceHistory.mockResolvedValue({
    ok: true,
    data: { workspaceId: 'ws_0123456789', days: 7, snoozedUntilUtc: futureUtc(7) },
  });
  dialogStub.warning.mockImplementation((opts: { onPositiveClick?: () => void | Promise<void> }) => opts.onPositiveClick?.());
  copyStub.mockResolvedValue(true);
});

describe('未登记历史库清单面板', () => {
  it('有孤儿时渲染完整清单，未登记项标注「未登记 / 孤儿」而非空括号，并支持复制 ID', async () => {
    const item = makeItem('ws_0123456789');
    const wrapper = await mountWith([item, makeItem('ws_abcdef0123', { sizeBytes: 4096 })]);

    expect(wrapper.find('[data-testid="orphan-history-panel"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="orphan-history-count"]').text()).toContain('2');
    const row = wrapper.find('[data-testid="orphan-history-row-ws_0123456789"]');
    expect(row.text()).toContain('ws_0123456789');
    expect(row.text()).toContain('未登记 / 孤儿');
    expect(row.text()).toContain('未处理');
    expect(row.text()).toContain('D:\\Data\\sessions\\ws_0123456789\\history.db');
    expect(row.text()).toContain('2.00 MB');
    expect(row.text()).not.toContain('（）');

    await wrapper.find('[data-testid="orphan-history-copy-id-ws_0123456789"]').trigger('click');
    await flushPromises();
    expect(copyStub).toHaveBeenCalledWith('ws_0123456789');
    expect(messageStub.success).toHaveBeenCalled();
  });

  it('点删除弹不可恢复确认，文案完整覆盖 ID / 路径 / 占用 / 精确范围 / 不可恢复', async () => {
    const item = makeItem('ws_0123456789');
    const wrapper = await mountWith([item]);

    await wrapper.find('[data-testid="orphan-history-delete-btn-ws_0123456789"]').trigger('click');
    await flushPromises();

    expect(dialogStub.warning).toHaveBeenCalledTimes(1);
    const opts = dialogStub.warning.mock.calls[0][0];
    expect(opts.title).toBe('删除未登记的历史库');
    expect(opts.positiveText).toBe('确认删除（不可恢复）');
    expect(opts.negativeText).toBe('取消');
    expect(opts.content).toContain('ws_0123456789');
    expect(opts.content).toContain('复制 ID');
    expect(opts.content).toContain('D:\\Data\\sessions\\ws_0123456789\\history.db');
    expect(opts.content).toContain('2.0 MB');
    expect(opts.content).toContain('索引中无此工作区，疑似已解绑/残留');
    expect(opts.content).toContain('精确删除范围：仅删除该目录下 history.db / 备份 / WAL / SHM 与会话附件');
    expect(opts.content).toContain('不触碰工作区索引与项目源码文件');
    expect(opts.content).toContain('删除后不可恢复，本操作不做备份');
  });

  it('确认删除成功移除行并刷新，失败保留行、报 errorCode 且不自动静默', async () => {
    const item = makeItem('ws_0123456789');
    const wrapper = await mountWith([item]);
    const health = useWorkspaceHealthStore();

    await wrapper.find('[data-testid="orphan-history-delete-btn-ws_0123456789"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.deleteOrphanWorkspaceHistory).toHaveBeenCalledWith('ws_0123456789');
    expect(messageStub.success).toHaveBeenCalled();
    expect(wrapper.find('[data-testid="orphan-history-row-ws_0123456789"]').exists()).toBe(false);
    expect(health.alertCount).toBe(0);

    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([item]));
    bridgeStub.deleteOrphanWorkspaceHistory.mockResolvedValueOnce({
      ok: false,
      code: 'SESSION_DELETE_FAILED',
      message: '删除失败',
      data: {
        deleted: false,
        alreadyAbsent: false,
        workspaceId: 'ws_0123456789',
        failedPaths: ['D:\\Data\\sessions\\ws_0123456789\\history.db'],
        consecutiveFailureCount: 3,
        forceAlert: true,
        errorCode: 'SESSION_DELETE_FAILED',
        message: '删除失败',
      },
    });
    await health.refresh();
    await flushPromises();
    expect(wrapper.find('[data-testid="orphan-history-row-ws_0123456789"]').exists()).toBe(true);

    await wrapper.find('[data-testid="orphan-history-delete-btn-ws_0123456789"]').trigger('click');
    await flushPromises();
    expect(messageStub.error).toHaveBeenCalledWith('SESSION_DELETE_FAILED');
    expect(wrapper.find('[data-testid="orphan-history-row-ws_0123456789"]').exists()).toBe(true);
    expect(bridgeStub.snoozeOrphanWorkspaceHistory).not.toHaveBeenCalled();
    expect(health.alertCount).toBe(1);
  });

  it('忙碌期间禁用删除按钮，防止重复提交', async () => {
    const wrapper = await mountWith([makeItem('ws_0123456789')]);
    const health = useWorkspaceHealthStore();
    health.busy = true;
    await flushPromises();
    expect(wrapper.find('[data-testid="orphan-history-delete-btn-ws_0123456789"]').attributes('disabled')).toBeDefined();
    await wrapper.find('[data-testid="orphan-history-delete-btn-ws_0123456789"]').trigger('click');
    expect(dialogStub.warning).not.toHaveBeenCalled();
  });

  it('点「7 天不提醒」静默并递减角标，取消静默传 0 立即提醒', async () => {
    const items = [makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')];
    const wrapper = await mountWith(items);
    const health = useWorkspaceHealthStore();
    expect(health.alertCount).toBe(2);

    bridgeStub.snoozeOrphanWorkspaceHistory.mockResolvedValueOnce({
      ok: true,
      data: { workspaceId: 'ws_aaaaaaaaaa', days: 7, snoozedUntilUtc: futureUtc(7) },
    });
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(
      scanResponse(items, { ws_aaaaaaaaaa: { snoozedUntilUtc: futureUtc(7), days: 7 } })
    );
    await wrapper.find('[data-testid="orphan-history-snooze-7-ws_aaaaaaaaaa"]').trigger('click');
    await flushPromises();

    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenCalledWith('ws_aaaaaaaaaa', 7);
    expect(health.alertCount).toBe(1);
    expect(wrapper.find('[data-testid="orphan-history-snooze-tag-ws_aaaaaaaaaa"]').text()).toContain('已静默，剩余 7 天');
    expect(wrapper.find('[data-testid="orphan-history-snooze-manager"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="orphan-history-row-ws_aaaaaaaaaa"]').exists()).toBe(true);

    bridgeStub.snoozeOrphanWorkspaceHistory.mockResolvedValueOnce({
      ok: true,
      data: { workspaceId: 'ws_aaaaaaaaaa', days: 0, snoozedUntilUtc: '' },
    });
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse(items, {}));
    await wrapper.find('[data-testid="orphan-history-unsnooze-ws_aaaaaaaaaa"]').trigger('click');
    await flushPromises();

    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenLastCalledWith('ws_aaaaaaaaaa', 0);
    expect(health.alertCount).toBe(2);
    expect(wrapper.find('[data-testid="orphan-history-snooze-manager"]').exists()).toBe(false);
  });

  it('静默管理「全部重置」逐项传 0 清静默', async () => {
    const items = [makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')];
    const snoozes = {
      ws_aaaaaaaaaa: { snoozedUntilUtc: futureUtc(1), days: 1 },
      ws_bbbbbbbbbb: { snoozedUntilUtc: futureUtc(30), days: 30 },
    };
    const wrapper = await mountWith(items, snoozes);
    const health = useWorkspaceHealthStore();
    expect(health.alertCount).toBe(0);

    bridgeStub.snoozeOrphanWorkspaceHistory.mockImplementation(async (id: string, days: number) => ({
      ok: true,
      data: { workspaceId: id, days, snoozedUntilUtc: '' },
    }));
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse(items, {}));
    await wrapper.find('[data-testid="orphan-history-reset-snoozes"]').trigger('click');
    await flushPromises();

    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenCalledTimes(2);
    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenCalledWith('ws_aaaaaaaaaa', 0);
    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenCalledWith('ws_bbbbbbbbbb', 0);
    expect(health.alertCount).toBe(2);
  });

  it('forceAlert 项即使静默仍计入角标并展示连续失败强提示', async () => {
    const items = [makeItem('ws_aaaaaaaaaa', { forceAlert: true, consecutiveFailureCount: 3 }), makeItem('ws_bbbbbbbbbb')];
    const snoozes = {
      ws_aaaaaaaaaa: { snoozedUntilUtc: futureUtc(1), days: 1 },
      ws_bbbbbbbbbb: { snoozedUntilUtc: futureUtc(1), days: 1 },
    };
    const wrapper = await mountWith(items, snoozes);
    const health = useWorkspaceHealthStore();

    expect(health.alertCount).toBe(1);
    expect(wrapper.find('[data-testid="orphan-history-force-alert-ws_aaaaaaaaaa"]').text()).toContain('连续失败 3 次 · 强制提醒');
    expect(wrapper.find('[data-testid="orphan-history-snooze-tag-ws_bbbbbbbbbb"]').text()).toContain('已静默，剩余 1 天');
  });

  it('能力门不支持、Mock 模式或空清单时整块不渲染', async () => {
    stateStub.supported.clear();
    const unsupported = await mountWith([makeItem('ws_aaaaaaaaaa')]);
    expect(unsupported.find('[data-testid="orphan-history-panel"]').exists()).toBe(false);
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();

    stateStub.supported = new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']);
    stateStub.mock = true;
    const mocked = await mountWith([makeItem('ws_aaaaaaaaaa')]);
    expect(mocked.find('[data-testid="orphan-history-panel"]').exists()).toBe(false);
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();

    stateStub.mock = false;
    const empty = await mountWith([]);
    expect(empty.find('[data-testid="orphan-history-panel"]').exists()).toBe(false);
  });
});
