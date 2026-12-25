import { defineStore } from 'pinia';
import { computed, ref } from 'vue';
import {
  getHostBridge,
  haloEventBus,
  isBridgeMock,
  supportsHostBridgeMethod,
  type BridgeResponse,
  type OrphanWorkspaceHistoryDeleteResult,
  type OrphanWorkspaceHistoryItem,
  type OrphanWorkspaceHistorySnoozeResult,
} from '@shared/bridge/hostBridge';
import { filterAlertableOrphans } from '@features/settings/utils/workspaceHealth';

type ScanState = 'idle' | 'scanning' | 'ok' | 'failed' | 'unsupported';
type SnoozeProjection = Record<string, { untilMs: number; days: number }>;
type RawSnoozes = Record<string, { snoozedUntilUtc: string; days: number }>;

/** 后端 snoozes 的 UTC 到期字符串投影为毫秒；非法条目忽略。 */
function projectSnoozes(raw: RawSnoozes | null | undefined): SnoozeProjection {
  const result: SnoozeProjection = {};
  if (!raw || typeof raw !== 'object') return result;
  for (const [key, entry] of Object.entries(raw)) {
    if (!entry || typeof entry !== 'object') continue;
    const untilMs = Date.parse(entry.snoozedUntilUtc);
    if (!Number.isFinite(untilMs)) continue;
    result[key.toLowerCase()] = { untilMs, days: Number.isFinite(entry.days) ? entry.days : 0 };
  }
  return result;
}

/** 孤儿历史库单一真相源：扫描结果、静默投影与删除/静默操作共用同一份状态。 */
export const useWorkspaceHealthStore = defineStore('workspaceHealth', () => {
  const scanState = ref<ScanState>('idle');
  const items = ref<OrphanWorkspaceHistoryItem[]>([]);
  const scannedAtUtc = ref('');
  const skippedReason = ref<string | null>(null);
  const snoozes = ref<SnoozeProjection>({});
  const busy = ref(false);

  let inFlight = false;
  let requestSeq = 0;
  let unsubStorage: (() => void) | null = null;

  function supportsMethod(method: string): boolean {
    try {
      return supportsHostBridgeMethod(method);
    } catch {
      return false;
    }
  }

  function resetEmpty(): void {
    items.value = [];
    snoozes.value = {};
    scannedAtUtc.value = '';
    skippedReason.value = null;
  }

  /** force 用于删除/静默/存储变更后的强制重扫，避免被旧 in-flight 挡住。 */
  async function scan(force = false): Promise<void> {
    if (isBridgeMock()) {
      scanState.value = 'idle';
      return;
    }
    if (!supportsMethod('scanOrphanWorkspaceHistory')) {
      scanState.value = 'unsupported';
      resetEmpty();
      return;
    }
    if (inFlight && !force) return;
    const seq = ++requestSeq;
    inFlight = true;
    scanState.value = 'scanning';
    try {
      const res = await getHostBridge().scanOrphanWorkspaceHistory();
      if (seq !== requestSeq) return;
      if (!res.ok || !res.data) {
        scanState.value = 'failed';
        return;
      }
      const data = res.data;
      items.value = Array.isArray(data.items) ? [...data.items] : [];
      snoozes.value = projectSnoozes(data.snoozes);
      scannedAtUtc.value = data.scannedAtUtc ?? '';
      skippedReason.value = data.skippedReason ?? null;
      scanState.value = 'ok';
    } catch {
      if (seq !== requestSeq) return;
      scanState.value = 'failed';
    } finally {
      if (seq === requestSeq) inFlight = false;
    }
  }

  function refresh(): Promise<void> {
    return scan(true);
  }

  /** 成功（含 alreadyAbsent）移除项并清静默后刷新；失败保留项与静默、不自动静默。 */
  async function deleteOrphan(id: string): Promise<BridgeResponse<OrphanWorkspaceHistoryDeleteResult> | null> {
    if (isBridgeMock() || !supportsMethod('deleteOrphanWorkspaceHistory')) return null;
    if (busy.value) return null;
    busy.value = true;
    try {
      const res = await getHostBridge().deleteOrphanWorkspaceHistory(id);
      const data = res.data;
      if (res.ok && (data?.deleted || data?.alreadyAbsent)) {
        const key = id.toLowerCase();
        items.value = items.value.filter((item) => item.workspaceId.toLowerCase() !== key);
        delete snoozes.value[key];
        await refresh();
      }
      return res;
    } catch {
      return { ok: false, code: 'ORPHAN_HISTORY_DELETE_FAILED', message: '孤儿历史库删除通道不可用' };
    } finally {
      busy.value = false;
    }
  }

  async function snoozeOrphan(id: string, days: number): Promise<BridgeResponse<OrphanWorkspaceHistorySnoozeResult> | null> {
    if (isBridgeMock() || !supportsMethod('snoozeOrphanWorkspaceHistory')) return null;
    if (busy.value) return null;
    busy.value = true;
    try {
      const res = await getHostBridge().snoozeOrphanWorkspaceHistory(id, days);
      if (res.ok && res.data) {
        const key = id.toLowerCase();
        if (days === 0) {
          // 清静默立即投影移除，即使后续 refresh 失败也不残留旧到期时间。
          delete snoozes.value[key];
        } else {
          const untilMs = Date.parse(res.data.snoozedUntilUtc);
          if (Number.isFinite(untilMs)) {
            snoozes.value = { ...snoozes.value, [key]: { untilMs, days: res.data.days } };
          }
        }
        await refresh();
      }
      return res;
    } catch {
      return { ok: false, code: 'ORPHAN_HISTORY_SNOOZE_FAILED', message: '孤儿历史库静默通道不可用' };
    } finally {
      busy.value = false;
    }
  }

  function watchStorageChange(): void {
    if (unsubStorage) return;
    unsubStorage = haloEventBus.on('storage:changed', () => {
      void refresh();
    });
  }

  function stopWatchingStorageChange(): void {
    unsubStorage?.();
    unsubStorage = null;
  }

  const alertableItems = computed(() => filterAlertableOrphans(items.value, Date.now(), snoozes.value));
  const alertCount = computed(() => alertableItems.value.length);

  watchStorageChange();

  return {
    scanState,
    items,
    scannedAtUtc,
    skippedReason,
    snoozes,
    busy,
    scan,
    deleteOrphan,
    snoozeOrphan,
    refresh,
    watchStorageChange,
    stopWatchingStorageChange,
    alertableItems,
    alertCount,
  };
});
