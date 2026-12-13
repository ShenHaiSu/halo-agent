/** 历史区单轮正文就绪注册表：摘要区登记子盒实例，滚底与目录跳转共用同一份等待原语。 */
import type TimelineProcessBox from '@features/session/components/TimelineProcessBox.vue';

/** 子盒对外只读暴露的正文状态（与组件 defineExpose 形状一致）。 */
export interface TimelineProcessBoxInstance {
  readonly isFinalLoading: boolean;
  readonly isFinalReady: boolean;
  readonly hasFinalBlock: { value: boolean };
  readonly finalMarkdown: { value: string };
  reloadFinal: () => Promise<void>;
}

type BoxComponent = InstanceType<typeof TimelineProcessBox>;

/** turnId → 子盒实例；随挂载登记、随卸载注销，会话切换时整表清空。 */
const boxByTurnId = new Map<string, TimelineProcessBoxInstance>();
/** 锚点键 → turnId；正文锚点键为正文块 id 本身，只能靠登记反查，不得按字符串猜。 */
const turnIdByAnchorKey = new Map<string, string>();
let latestTurnId = '';

function asBoxInstance(el: unknown): TimelineProcessBoxInstance | null {
  if (el == null || typeof el !== 'object') return null;
  const exposed = el as {
    isFinalReady?: unknown;
    isFinalLoading?: unknown;
    hasFinalBlock?: unknown;
    finalMarkdown?: unknown;
    reloadFinal?: unknown;
    $?: { exposed?: Record<string, unknown> | null; proxy?: unknown };
  };
  if (typeof exposed.reloadFinal === 'function' && 'isFinalReady' in exposed) {
    return el as unknown as TimelineProcessBoxInstance;
  }
  const proxy = exposed.$?.proxy;
  if (proxy && proxy !== el) return asBoxInstance(proxy);
  const raw = exposed.$?.exposed;
  if (!raw || typeof raw !== 'object') return null;
  const unwrap = (v: unknown): unknown => {
    if (v && typeof v === 'object' && 'value' in (v as Record<string, unknown>)) {
      return (v as { value: unknown }).value;
    }
    return v;
  };
  const reloadRaw = raw.reloadFinal;
  const reloadFinal =
    typeof reloadRaw === 'function'
      ? (reloadRaw as () => Promise<void>)
      : typeof exposed.reloadFinal === 'function'
        ? (exposed.reloadFinal as () => Promise<void>)
        : null;
  if (!reloadFinal) return null;
  const adapter: TimelineProcessBoxInstance = {
    get isFinalLoading(): boolean {
      return Boolean(unwrap(raw.isFinalLoading ?? exposed.isFinalLoading));
    },
    get isFinalReady(): boolean {
      return Boolean(unwrap(raw.isFinalReady ?? exposed.isFinalReady));
    },
    get hasFinalBlock(): { value: boolean } {
      const v = raw.hasFinalBlock ?? exposed.hasFinalBlock;
      return v && typeof v === 'object' && 'value' in (v as Record<string, unknown>)
        ? (v as { value: boolean })
        : { value: Boolean(unwrap(v)) };
    },
    get finalMarkdown(): { value: string } {
      const v = raw.finalMarkdown ?? exposed.finalMarkdown;
      return v && typeof v === 'object' && 'value' in (v as Record<string, unknown>)
        ? (v as unknown as { value: string })
        : { value: String(unwrap(v) ?? '') };
    },
    reloadFinal,
  };
  return adapter;
}

export function registerTurnBox(turnId: string, el: unknown): void {
  const id = String(turnId || '');
  if (!id) return;
  if (el == null) {
    boxByTurnId.delete(id);
    if (latestTurnId === id) {
      const keys = [...boxByTurnId.keys()];
      latestTurnId = keys.length > 0 ? keys[keys.length - 1] : '';
    }
    return;
  }
  const box = asBoxInstance(el);
  if (!box) return;
  boxByTurnId.set(id, box);
  latestTurnId = id;
}

export function registerAnchorTurn(anchorKey: string, turnId: string): void {
  const a = String(anchorKey || '');
  const t = String(turnId || '');
  if (a && t) turnIdByAnchorKey.set(a, t);
}

/** 会话切换时清表；子盒随卸载回调注销，锚点随重新收集登记。 */
export function clearReadyRegistry(): void {
  boxByTurnId.clear();
  turnIdByAnchorKey.clear();
  latestTurnId = '';
}

function pollReady(check: () => boolean, timeoutMs: number, signal?: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    const start = Date.now();
    const tick = () => {
      if (signal?.aborted) return resolve(false);
      let ready = false;
      try {
        ready = check();
      } catch {
        ready = false;
      }
      if (ready) return resolve(true);
      if (Date.now() - start >= Math.max(0, timeoutMs)) return resolve(false);
      setTimeout(tick, 50);
    };
    tick();
  });
}

/** 等待单轮正文就绪；未注册（紧凑轮等）视为立即就绪。 */
export function waitForTurnReady(turnId: string, timeoutMs = 8000, signal?: AbortSignal): Promise<boolean> {
  return pollReady(
    () => {
      const box = boxByTurnId.get(String(turnId || ''));
      if (!box) return true;
      try {
        return Boolean(box.isFinalReady);
      } catch {
        return true;
      }
    },
    timeoutMs,
    signal
  );
}

/** 按锚点键等对应轮就绪；未知键立即就绪。 */
export function waitForAnchorReady(anchorKey: string, timeoutMs = 8000, signal?: AbortSignal): Promise<boolean> {
  const turnId = turnIdByAnchorKey.get(String(anchorKey || ''));
  if (!turnId) return Promise.resolve(true);
  return waitForTurnReady(turnId, timeoutMs, signal);
}

/** 等最后登记轮就绪（滚底专用，超时由调用方传入）。 */
export function waitForLatestReady(timeoutMs = 3000, signal?: AbortSignal): Promise<boolean> {
  if (!latestTurnId) return Promise.resolve(true);
  return waitForTurnReady(latestTurnId, timeoutMs, signal);
}

/** 等全部已注册子盒就绪；仅作兜底按需调用，不作每次滚动的默认前置。 */
export function waitAllReady(timeoutMs = 8000, signal?: AbortSignal): Promise<boolean> {
  return pollReady(
    () => {
      for (const box of boxByTurnId.values()) {
        try {
          if (!box.isFinalReady) return false;
        } catch {
          /* 读不到状态的子盒不阻塞 */
        }
      }
      return true;
    },
    timeoutMs,
    signal
  );
}

export type { BoxComponent };
