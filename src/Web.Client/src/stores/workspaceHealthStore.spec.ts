import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import type { OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';

const { bridgeStub, eventBusStub, stateStub } = vi.hoisted(() => ({
  bridgeStub: {
    scanOrphanWorkspaceHistory: vi.fn(),
    deleteOrphanWorkspaceHistory: vi.fn(),
    snoozeOrphanWorkspaceHistory: vi.fn(),
  },
  eventBusStub: {
    on: vi.fn(),
  },
  stateStub: {
    mock: false,
    supported: new Set<string>(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']),
  },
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

import { useWorkspaceHealthStore } from './workspaceHealthStore';

const NOW = Date.parse('2026-12-25T00:00:00.000Z');

function makeItem(workspaceId: string, overrides: Partial<OrphanWorkspaceHistoryItem> = {}): OrphanWorkspaceHistoryItem {
  return {
    workspaceId,
    databasePath: `D:\\Data\\sessions\\${workspaceId}\\history.db`,
    sizeBytes: 4096,
    detectedAtUtc: '2026-12-25T00:00:00.000Z',
    consecutiveFailureCount: 0,
    forceAlert: false,
    ...overrides,
  };
}

function scanResponse(items: OrphanWorkspaceHistoryItem[], snoozes: Record<string, { snoozedUntilUtc: string; days: number }> = {}) {
  return { ok: true, data: { items, snoozes, scannedAtUtc: '2026-12-25T00:00:00.000Z', skippedReason: null } };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

let storageChanged: (() => void) | null;

beforeEach(() => {
  setActivePinia(createPinia());
  vi.resetAllMocks();
  stateStub.mock = false;
  stateStub.supported = new Set(['scanOrphanWorkspaceHistory', 'deleteOrphanWorkspaceHistory', 'snoozeOrphanWorkspaceHistory']);
  storageChanged = null;
  eventBusStub.on.mockImplementation((eventType: string, handler: (payload: unknown, timestamp: number) => void) => {
    if (eventType === 'storage:changed') storageChanged = () => handler(null, 0);
    return vi.fn();
  });
  bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(scanResponse([makeItem('ws_aaaaaaaaaa')]));
  bridgeStub.deleteOrphanWorkspaceHistory.mockResolvedValue({
    ok: true,
    data: {
      deleted: true,
      alreadyAbsent: false,
      workspaceId: 'ws_aaaaaaaaaa',
      failedPaths: [],
      consecutiveFailureCount: 0,
      forceAlert: false,
      errorCode: null,
      message: null,
    },
  });
  bridgeStub.snoozeOrphanWorkspaceHistory.mockResolvedValue({
    ok: true,
    data: {
      workspaceId: 'ws_aaaaaaaaaa',
      days: 7,
      snoozedUntilUtc: new Date(NOW + 7 * 86_400_000).toISOString(),
    },
  });
});

describe('孤儿历史库单一真相源 store', () => {
  it('能力门不支持时进入 unsupported 且零提示、零桥调用', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const error = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    stateStub.supported.clear();

    const store = useWorkspaceHealthStore();
    await store.scan();

    expect(store.scanState).toBe('unsupported');
    expect(store.items).toEqual([]);
    expect(store.alertCount).toBe(0);
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();
    expect(warn).not.toHaveBeenCalled();
    expect(error).not.toHaveBeenCalled();
    warn.mockRestore();
    error.mockRestore();
  });

  it('Mock 模式整段跳过扫描，保持 idle', async () => {
    stateStub.mock = true;
    const store = useWorkspaceHealthStore();
    await store.scan();

    expect(store.scanState).toBe('idle');
    expect(bridgeStub.scanOrphanWorkspaceHistory).not.toHaveBeenCalled();
  });

  it('扫描单飞去重，且强制刷新时过期序号回包被丢弃', async () => {
    const first = deferred<ReturnType<typeof scanResponse>>();
    bridgeStub.scanOrphanWorkspaceHistory
      .mockReturnValueOnce(first.promise)
      .mockResolvedValueOnce(scanResponse([makeItem('ws_bbbbbbbbbb')]));
    const store = useWorkspaceHealthStore();

    const p1 = store.scan();
    const p2 = store.scan();
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(1);
    expect(store.scanState).toBe('scanning');

    const p3 = store.refresh();
    await p3;
    first.resolve(scanResponse([makeItem('ws_aaaaaaaaaa')]));
    await Promise.all([p1, p2]);

    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(2);
    expect(store.scanState).toBe('ok');
    expect(store.items.map((i) => i.workspaceId)).toEqual(['ws_bbbbbbbbbb']);
  });

  it('删除成功移除该项、清静默并触发刷新', async () => {
    bridgeStub.scanOrphanWorkspaceHistory
      .mockResolvedValueOnce(
        scanResponse([makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')], {
          ws_aaaaaaaaaa: { snoozedUntilUtc: new Date(NOW + 86_400_000).toISOString(), days: 1 },
        })
      )
      .mockResolvedValueOnce(scanResponse([makeItem('ws_bbbbbbbbbb')]));
    const store = useWorkspaceHealthStore();
    await store.scan();
    expect(store.alertCount).toBe(1);

    const res = await store.deleteOrphan('ws_aaaaaaaaaa');

    expect(res?.ok).toBe(true);
    expect(store.items.map((i) => i.workspaceId)).toEqual(['ws_bbbbbbbbbb']);
    expect(store.snoozes['ws_aaaaaaaaaa']).toBeUndefined();
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(2);
    expect(store.alertCount).toBe(1);
  });

  it('删除失败保留项与静默，带回 errorCode/failedPaths 且不自动静默', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValue(
      scanResponse([makeItem('ws_aaaaaaaaaa')], {
        ws_aaaaaaaaaa: { snoozedUntilUtc: new Date(NOW + 86_400_000).toISOString(), days: 1 },
      })
    );
    bridgeStub.deleteOrphanWorkspaceHistory.mockResolvedValue({
      ok: false,
      code: 'SESSION_DELETE_FAILED',
      message: '删除失败',
      data: {
        deleted: false,
        alreadyAbsent: false,
        workspaceId: 'ws_aaaaaaaaaa',
        failedPaths: ['D:\\Data\\sessions\\ws_aaaaaaaaaa\\history.db'],
        consecutiveFailureCount: 3,
        forceAlert: true,
        errorCode: 'SESSION_DELETE_FAILED',
        message: '删除失败',
      },
    });
    const store = useWorkspaceHealthStore();
    await store.scan();
    expect(store.alertCount).toBe(0);

    const res = await store.deleteOrphan('ws_aaaaaaaaaa');

    expect(res?.ok).toBe(false);
    expect(res?.data?.errorCode).toBe('SESSION_DELETE_FAILED');
    expect(res?.data?.failedPaths).toEqual(['D:\\Data\\sessions\\ws_aaaaaaaaaa\\history.db']);
    expect(store.items.map((i) => i.workspaceId)).toEqual(['ws_aaaaaaaaaa']);
    expect(store.snoozes['ws_aaaaaaaaaa']).toBeDefined();
    expect(store.alertCount).toBe(0);
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(1);
    vi.useRealTimers();
  });

  it('静默成功后更新投影、触发刷新且角标计数立即递减', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    bridgeStub.scanOrphanWorkspaceHistory
      .mockResolvedValueOnce(scanResponse([makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')]))
      .mockResolvedValueOnce(
        scanResponse([makeItem('ws_aaaaaaaaaa'), makeItem('ws_bbbbbbbbbb')], {
          ws_aaaaaaaaaa: { snoozedUntilUtc: new Date(NOW + 7 * 86_400_000).toISOString(), days: 7 },
        })
      );
    const store = useWorkspaceHealthStore();
    await store.scan();
    expect(store.alertCount).toBe(2);

    const res = await store.snoozeOrphan('ws_aaaaaaaaaa', 7);

    expect(res?.ok).toBe(true);
    expect(store.snoozes['ws_aaaaaaaaaa']).toEqual({ untilMs: NOW + 7 * 86_400_000, days: 7 });
    expect(store.alertCount).toBe(1);
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(2);
    vi.useRealTimers();
  });

  it('days=0 清静默立即移除本地投影，后续 refresh 失败也不残留旧到期时间', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(NOW);
    bridgeStub.scanOrphanWorkspaceHistory
      .mockResolvedValueOnce(
        scanResponse([makeItem('ws_aaaaaaaaaa')], {
          ws_aaaaaaaaaa: { snoozedUntilUtc: new Date(NOW + 7 * 86_400_000).toISOString(), days: 7 },
        })
      )
      .mockResolvedValueOnce({ ok: false, code: 'SCAN_FAILED', message: '重扫失败' });
    bridgeStub.snoozeOrphanWorkspaceHistory.mockResolvedValueOnce({
      ok: true,
      data: { workspaceId: 'ws_aaaaaaaaaa', days: 0, snoozedUntilUtc: '' },
    });
    const store = useWorkspaceHealthStore();
    await store.scan();
    expect(store.alertCount).toBe(0);

    const res = await store.snoozeOrphan('ws_aaaaaaaaaa', 0);

    expect(bridgeStub.snoozeOrphanWorkspaceHistory).toHaveBeenCalledWith('ws_aaaaaaaaaa', 0);
    expect(res?.ok).toBe(true);
    expect(store.snoozes['ws_aaaaaaaaaa']).toBeUndefined();
    expect(store.alertCount).toBe(1);
    expect(store.scanState).toBe('failed');
    vi.useRealTimers();
  });

  it('storage:changed 事件触发重扫', async () => {
    const store = useWorkspaceHealthStore();
    await store.scan();
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(1);

    bridgeStub.scanOrphanWorkspaceHistory.mockResolvedValueOnce(scanResponse([makeItem('ws_cccccccccc')]));
    if (!storageChanged) throw new Error('尚未监听存储变更');
    storageChanged();
    await vi.waitFor(() => expect(store.items.map((i) => i.workspaceId)).toEqual(['ws_cccccccccc']));
    expect(bridgeStub.scanOrphanWorkspaceHistory).toHaveBeenCalledTimes(2);
  });
});
