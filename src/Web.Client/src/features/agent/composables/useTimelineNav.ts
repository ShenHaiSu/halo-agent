/**
 * need19：时间轴锚点注册表 + 跳转（模块内 Map，非响应式）。
 * 使用方：WorkbenchView provide → MessageTimeline/SubHistoryView 注册 → HistoryTocPanel 跳转
 */
import { inject, provide, ref, type InjectionKey } from 'vue';
import { reduceTranscriptScroll, type ScrollGesture, type ScrollState } from '@features/session/utils/transcriptScroll';

export type JumpBehavior = 'auto' | 'smooth';
export interface ScrollToAnchorOptions {
  behavior?: JumpBehavior;
  highlight?: boolean;
  highlightMs?: number;
  paddingTop?: number;
  /** 锚点缺失时的兜底：按索引找最近的更早锚点；默认 true */
  fallbackNearest?: boolean;
  /** 未挂载时先挂载再跳；返回 true 表示已就绪 */
  ensureMounted?: (key: string) => Promise<boolean>;
  /** 发生 fallback 时通知调用方弹 Toast */
  onFallback?: (usedKey: string, requestedKey: string) => void;
  signal?: AbortSignal;
}

export interface TimelineNav {
  register(key: string, el: HTMLElement): void;
  unregister(key: string): void;
  clear(): void;
  setContainer(el: HTMLElement | null): void;
  setOrder(keys: string[]): void;
  setBottomSettler(fn: (() => void) | null): void;
  scrollToAnchor(key: string, opts?: ScrollToAnchorOptions): Promise<boolean>;
  scrollToBottom(): void;
  keys(): string[];
  /** 导航单调号：连续点击时过期跳转丢弃 */
  navEpoch(): number;
}

const FLASH_CLASS = 'timeline-anchor-flash';
const domIdOf = (key: string): string => `halo-msg-${key.replace(/[^A-Za-z0-9_-]/g, '_')}`;

export function createTimelineNav(): TimelineNav {
  const registry = new Map<string, HTMLElement>();
  let container: HTMLElement | null = null;
  let order: string[] = [];
  let activeEl: HTMLElement | null = null;
  let activeTimer: number | null = null;
  let epoch = 0;
  let bottomSettler: (() => void) | null = null;

  function highlight(el: HTMLElement, ms: number): void {
    try {
      if (activeEl && activeEl !== el) activeEl.classList.remove(FLASH_CLASS);
      if (activeTimer !== null) window.clearTimeout(activeTimer);
      activeEl = el;
      el.classList.add(FLASH_CLASS);
      activeTimer = window.setTimeout(() => {
        try {
          el.classList.remove(FLASH_CLASS);
        } catch {
          /* ignore */
        }
        if (activeEl === el) activeEl = null;
        activeTimer = null;
      }, ms);
    } catch {
      /* ignore */
    }
  }

  function resolveKey(key: string, fallbackNearest: boolean): { el: HTMLElement; key: string } | null {
    const hit = registry.get(key);
    if (hit) return { el: hit, key };
    if (!fallbackNearest || order.length === 0) return null;
    const i = order.indexOf(key);
    const start = i < 0 ? order.length - 1 : i;
    for (let j = start - 1; j >= 0; j--) {
      const el = registry.get(order[j]);
      if (el) return { el, key: order[j] };
    }
    for (let j = start + 1; j < order.length; j++) {
      const el = registry.get(order[j]);
      if (el) return { el, key: order[j] };
    }
    return null;
  }

  function lastRegisteredKey(): string {
    for (let j = order.length - 1; j >= 0; j--) {
      const k = order[j];
      if (k && registry.get(k)) return k;
    }
    const keys = [...registry.keys()];
    return keys.length > 0 ? keys[keys.length - 1] : '';
  }

  function waitScrollSettled(box: HTMLElement, isStale: () => boolean): Promise<boolean> {
    return new Promise((resolve) => {
      let finished = false;
      const finish = (value: boolean) => {
        if (finished) return;
        finished = true;
        try {
          box.removeEventListener('scrollend', onEnd);
        } catch {
          /* ignore */
        }
        if (timer !== null) {
          try {
            clearTimeout(timer);
          } catch {
            /* ignore */
          }
          timer = null;
        }
        if (raf !== 0) {
          try {
            cancelAnimationFrame(raf);
          } catch {
            /* ignore */
          }
          raf = 0;
        }
        resolve(value);
      };
      const onEnd = () => finish(true);
      let timer: ReturnType<typeof setTimeout> | null = setTimeout(() => finish(true), 600);
      let raf = 0;
      let lastTop = Number.NaN;
      let stableFrames = 0;
      const hasScrollEnd = (() => {
        try {
          return typeof box.addEventListener === 'function' && 'onscrollend' in box;
        } catch {
          return false;
        }
      })();
      if (hasScrollEnd) {
        try {
          box.addEventListener('scrollend', onEnd, { once: true, passive: true });
        } catch {
          /* 无 scrollend 时走三帧不变兜底 */
        }
      }
      const step = () => {
        if (finished) return;
        if (isStale()) return finish(false);
        let top = 0;
        try {
          top = box.scrollTop;
        } catch {
          return finish(false);
        }
        if (top === lastTop) {
          stableFrames += 1;
          if (stableFrames >= 3) return finish(true);
        } else {
          stableFrames = 0;
          lastTop = top;
        }
        try {
          raf = requestAnimationFrame(step);
        } catch {
          finish(true);
        }
      };
      try {
        raf = requestAnimationFrame(step);
      } catch {
        finish(true);
      }
      void timer;
    });
  }

  async function scrollToAnchor(rawKey: string, opts: ScrollToAnchorOptions = {}): Promise<boolean> {
    const myEpoch = ++epoch;
    try {
      if (opts.signal?.aborted) return false;
      if (opts.ensureMounted) {
        try {
          const ready = await opts.ensureMounted(rawKey);
          if (myEpoch !== epoch) return false;
          if (opts.signal?.aborted) return false;
          void ready;
        } catch (e) {
          console.warn('[timelineNav] ensureMounted failed:', e);
        }
      }
      if (myEpoch !== epoch) return false;
      if (bottomSettler && rawKey === lastRegisteredKey()) {
        try {
          bottomSettler();
        } catch {
          /* settle 入口异常不冒泡 */
        }
        return true;
      }
      const paddingTop = opts.paddingTop ?? 12;
      const direct = registry.get(rawKey);
      const resolved = direct ? { el: direct, key: rawKey } : resolveKey(rawKey, opts.fallbackNearest !== false);
      if (!resolved) return false;
      if (resolved.key !== rawKey) {
        try {
          opts.onFallback?.(resolved.key, rawKey);
        } catch {
          /* toast never blocks nav */
        }
      }
      const { el } = resolved;
      if (!container) {
        try {
          if (typeof el.scrollIntoView === 'function') el.scrollIntoView({ block: 'center' });
        } catch {
          /* jsdom may lack scrollIntoView */
        }
      } else {
        try {
          const cRect = container.getBoundingClientRect();
          const eRect = el.getBoundingClientRect();
          const target = container.scrollTop + (eRect.top - cRect.top) - paddingTop;
          const max = Math.max(0, container.scrollHeight - container.clientHeight);
          const top = Math.max(0, Math.min(max, target));
          const c = container as HTMLElement & { scrollTo?: (o: ScrollToOptions | number, y?: number) => void };
          if (typeof c.scrollTo === 'function') c.scrollTo({ top, behavior: opts.behavior ?? 'smooth' });
          else container.scrollTop = top;
        } catch {
          try {
            if (typeof el.scrollIntoView === 'function') el.scrollIntoView({ block: 'center' });
          } catch {
            /* ignore */
          }
        }
        // 跳后校正：等平滑动画落定后按目标元素偏移重算，吸收正文实高变化带来的漂移。
        try {
          const done = await waitScrollSettled(container, () => myEpoch !== epoch || !!opts.signal?.aborted);
          if (myEpoch !== epoch) return false;
          if (done && container) {
            await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
            if (myEpoch !== epoch) return false;
            const cRect2 = container.getBoundingClientRect();
            const eRect2 = el.getBoundingClientRect();
            const want = container.scrollTop + (eRect2.top - cRect2.top) - paddingTop;
            const max2 = Math.max(0, container.scrollHeight - container.clientHeight);
            const top2 = Math.max(0, Math.min(max2, want));
            if (Math.abs(top2 - container.scrollTop) > 1) {
              const c2 = container as HTMLElement & { scrollTo?: (o: ScrollToOptions | number, y?: number) => void };
              if (typeof c2.scrollTo === 'function') c2.scrollTo({ top: top2, behavior: 'auto' });
              else container.scrollTop = top2;
            }
          }
        } catch {
          /* 校正失败保持首次落位 */
        }
      }
      if (opts.highlight !== false) highlight(el, opts.highlightMs ?? 1200);
      return true;
    } catch (err) {
      console.warn('[timelineNav] scrollToAnchor failed:', err);
      return false;
    }
  }

  return {
    register(key, el) {
      if (!el) return;
      registry.set(key, el);
      if (!el.id) el.id = domIdOf(key);
    },
    unregister(key) {
      registry.delete(key);
    },
    clear() {
      registry.clear();
      activeEl = null;
    },
    setContainer(el) {
      container = el;
    },
    setOrder(keys) {
      order = keys.slice();
    },
    scrollToAnchor,
    navEpoch() {
      return epoch;
    },
    setBottomSettler(fn) {
      bottomSettler = fn;
    },
    scrollToBottom() {
      if (bottomSettler) {
        bottomSettler();
        return;
      }
      if (container) container.scrollTop = container.scrollHeight;
    },
    keys() {
      return order.slice();
    },
  };
}

export const TIMELINE_NAV_KEY: InjectionKey<TimelineNav> = Symbol('halo.timelineNav');

export function provideTimelineNav(nav: TimelineNav): void {
  provide(TIMELINE_NAV_KEY, nav);
}

/** 兜底：未 provide 时返回 no-op（避免单测/独立渲染崩溃） */
export function useTimelineNav(): TimelineNav {
  const nav = inject(TIMELINE_NAV_KEY, null);
  if (nav) return nav;
  const noop: TimelineNav = {
    register() {},
    unregister() {},
    clear() {},
    setContainer() {},
    setOrder() {},
    setBottomSettler() {},
    async scrollToAnchor() {
      return false;
    },
    scrollToBottom() {},
    keys() {
      return [];
    },
    navEpoch() {
      return 0;
    },
  };
  console.warn('[timelineNav] not provided; using no-op');
  return noop;
}
export interface BottomPinOpts {
  isLocked(): boolean;
  release(): void;
  /**
   * M2-2：用户是否处于「跟随」意图（false = 用户主动上翻）。
   * `pinnedRef` 是意图的真相源，几何距离只是它的近似——两者冲突时以意图为准。
   */
  isFollowing?(): boolean;
  /**
   * 落位前等待末轮正文就绪（由窗口装配层注入注册表等待，上限由注入方保证不挂起）。
   * 返回 Promise；内部以序号作废过期等待。
   */
  whenReady?: () => Promise<unknown>;
}
/**
 * M2-2：视为「贴底」的容差。
 * 需与 transcriptScroll 的手势判定（1px 上滚即解 pinned）保持同一量级，
 * 否则会出现「手势判为脱离、几何判为贴底」→ 用户上翻后又被拽回底部（R4 第二隐患）。
 */
export const PIN_TOLERANCE_PX = 24;
/** M2-1：单帧追上剩余距离的比例；配合 2px 下限，约 6~8 帧收敛。 */
export const FOLLOW_EASE_RATIO = 0.35;
/**
 * M2-1：计算下一帧的 scrollTop（纯函数，便于单测）。
 *
 * 分级位移：
 *  · force（发送/跳转/切会话）与大增量（> max(48, 0.6 × clientHeight)）→ 瞬移；
 *  · 流式跟随的小增量 → 渐进逼近，避免「每帧硬赋值」造成的顿挫。
 */
export function nextScrollTop(current: number, target: number, clientHeight: number, force: boolean): number {
  const delta = target - current;
  if (delta <= 0) return current;
  if (force || delta > Math.max(48, clientHeight * 0.6)) return target;
  // 位移越小越缓：最大步长 = ceil(delta * 0.35)，下限 2px 避免永远差 1~2px 追不上
  return current + Math.min(delta, Math.max(2, Math.ceil(delta * FOLLOW_EASE_RATIO)));
}
export interface BottomPin {
  forceToBottom(): void;
  scheduleToBottom(): void;
  cancelScheduled(): void;
  isPinnedToBottom(): boolean;
  scrollIfNeeded(force?: boolean): boolean;
  bindUserScroll(): void;
  unbindUserScroll(): void;
}
export function createBottomPin(getEl: () => HTMLElement | null, opts: BottomPinOpts): BottomPin {
  let raf = 0;
  let timer: number | null = null;
  let settleSeq = 0;
  function cancelScheduled(): void {
    if (raf) cancelAnimationFrame(raf);
    if (timer !== null) window.clearTimeout(timer);
    raf = 0;
    timer = null;
    settleSeq += 1;
  }
  function isPinnedToBottom(): boolean {
    const el = getEl();
    if (!el) return true;
    try {
      return el.scrollHeight - el.scrollTop - el.clientHeight <= PIN_TOLERANCE_PX;
    } catch (e) {
      console.warn('[timeline] pinned check failed:', e);
      return true;
    }
  }
  function scrollIfNeeded(force?: boolean): boolean {
    const el = getEl();
    if (!el) return false;
    try {
      if (opts.isLocked()) return false;
    } catch (e) {
      console.warn('[timeline] jump lock check failed:', e);
    }
    // M2-2：非强制路径额外尊重「跟随意图」，避免几何距离把上翻的用户拽回底部。
    if (!force) {
      try {
        if (opts.isFollowing && !opts.isFollowing()) return false;
      } catch (e) {
        console.warn('[timeline] follow check failed:', e);
      }
      if (!isPinnedToBottom()) return false;
    }
    const maxScroll = el.scrollHeight - el.clientHeight;
    if (maxScroll <= 0) return false;
    // 剩余距离 = 目标（maxScroll） - 当前 scrollTop。不能用 scrollHeight 直接相减：
    // 那会把 clientHeight 也算进 delta，导致「贴着底也被判成大跳」→ 渐进分支永远走不到。
    const delta = maxScroll - el.scrollTop;
    if (!force && delta <= 1.5) return false;
    el.scrollTop = nextScrollTop(el.scrollTop, maxScroll, el.clientHeight, !!force);
    return true;
  }
  async function settleToBottom(force: boolean): Promise<void> {
    const mine = ++settleSeq;
    try {
      if (opts.whenReady) {
        const ready = opts.whenReady() as Promise<unknown> & { catch?: unknown };
        if (ready && typeof ready.catch === 'function') {
          await Promise.race([Promise.resolve(ready).catch(() => undefined), new Promise<void>((resolve) => setTimeout(resolve, 3000))]);
        } else {
          await ready;
        }
      }
      if (mine !== settleSeq) return;
      await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
      await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
      if (mine !== settleSeq) return;
      let last = -1;
      for (let i = 0; i < 8; i++) {
        if (mine !== settleSeq) return;
        const el = getEl();
        if (!el) return;
        // 复用既有“合不合该滚”判定：锁期/脱离跟随的非强制路径在此短路，不抢控制权。
        if (!scrollIfNeeded(force)) return;
        const h = el.scrollHeight;
        if (h === last) return;
        last = h;
        await new Promise<void>((resolve) => setTimeout(resolve, 30));
      }
    } catch {
      /* 稳定收敛永不冒泡，失败保持当前落位 */
    }
  }
  function forceToBottom(): void {
    if (opts.whenReady) void settleToBottom(true);
    else scrollIfNeeded(true);
  }
  function scheduleToBottom(): void {
    if (raf) cancelAnimationFrame(raf);
    raf = requestAnimationFrame(() => {
      raf = requestAnimationFrame(() => {
        raf = 0;
        scrollIfNeeded();
      });
    });
    if (timer !== null) window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      timer = null;
      scrollIfNeeded();
    }, 200);
  }
  function onUserScrollIntent(): void {
    try {
      opts.release();
    } catch (e) {
      console.warn('[timeline] unlock failed:', e);
    }
  }
  function bindUserScroll(): void {
    const el = getEl();
    if (!el) return;
    el.addEventListener('wheel', onUserScrollIntent, { passive: true });
    el.addEventListener('touchstart', onUserScrollIntent, { passive: true });
    el.addEventListener('keydown', onUserScrollIntent);
  }
  function unbindUserScroll(): void {
    const el = getEl();
    if (!el) return;
    try {
      el.removeEventListener('wheel', onUserScrollIntent);
      el.removeEventListener('touchstart', onUserScrollIntent);
      el.removeEventListener('keydown', onUserScrollIntent);
    } catch (e) {
      console.warn('[timeline] unbind failed:', e);
    }
  }
  return { forceToBottom, scheduleToBottom, cancelScheduled, isPinnedToBottom, scrollIfNeeded, bindUserScroll, unbindUserScroll };
}
/** bigChange P2-3: pinned/showJump dual-mode state machine (reducer-backed). */
export interface FollowState {
  pinned: boolean;
  showJump: boolean;
}
export function useFollowMode(initial?: Partial<ScrollState>): {
  pinnedRef: ReturnType<typeof ref<boolean>>;
  showJump: ReturnType<typeof ref<boolean>>;
  releaseFollow: () => void;
  jumpToLatest: (scrollToBottom: () => void, onReturnToLatest?: () => void) => void;
  onSendRisingEdge: (scrollToBottom: () => void) => void;
  ingest: (distanceFromBottom: number, gesture: ScrollGesture) => void;
} {
  const pinnedRef = ref(initial?.pinned ?? true);
  const showJump = ref(initial?.showJump ?? !pinnedRef.value);
  function apply(s: ScrollState): void {
    pinnedRef.value = s.pinned;
    showJump.value = s.showJump;
  }
  function ingest(distanceFromBottom: number, gesture: ScrollGesture): void {
    apply(reduceTranscriptScroll(distanceFromBottom, gesture, { pinned: pinnedRef.value, showJump: showJump.value }));
  }
  function releaseFollow(): void {
    pinnedRef.value = false;
    showJump.value = true;
  }
  function jumpToLatest(scrollToBottom: () => void, onReturnToLatest?: () => void): void {
    pinnedRef.value = true;
    showJump.value = false;
    try {
      onReturnToLatest?.();
    } catch {
      /* ignore */
    }
    try {
      scrollToBottom();
    } catch (e) {
      console.warn('[timelineNav] jumpToLatest failed:', e);
    }
  }
  function onSendRisingEdge(scrollToBottom: () => void): void {
    pinnedRef.value = true;
    showJump.value = false;
    try {
      scrollToBottom();
    } catch (e) {
      console.warn('[timelineNav] send edge failed:', e);
    }
  }
  return { pinnedRef, showJump, releaseFollow, jumpToLatest, onSendRisingEdge, ingest };
}
