import { computed, nextTick, ref } from 'vue';
import type { ComputedRef, Ref } from 'vue';
import type { ComponentPublicInstance } from 'vue';
import type { TimelineEntry } from '@features/session/utils/turnGroup';
import { createBottomPin, PIN_TOLERANCE_PX, useFollowMode } from './useTimelineNav';
import type { TimelineNav } from './useTimelineNav';
import { waitForLatestReady } from './timelineReadyRegistry';
import { isP4SubOn } from '@features/need02/utils/need02Flags';
import type { Need02Flags } from '@features/need02/utils/need02Flags';
import { useUiStore } from '@/stores/uiStore';
import { useAgentStream } from '@features/agent/stores/useAgentStream';

const INITIAL_MOUNT = 15;
const WINDOW_MIN = 60;
const STEP = 40;
const NEAR_TOP_PX = 240;

function isNearTop(scrollTop: number, threshold = NEAR_TOP_PX): boolean {
  return Math.max(0, scrollTop) <= threshold;
}

function hiddenAboveByWeight(count: number, budget = 32): number {
  return Math.max(0, count - budget);
}

interface WindowDeps {
  timelineItems: ComputedRef<TimelineEntry[]> | Ref<TimelineEntry[]>;
  historyEntries: ComputedRef<TimelineEntry[]> | Ref<TimelineEntry[]>;
  need02Flags: Need02Flags;
  nav: TimelineNav;
}
/** 滚动与窗口：贴底跟随、阅读窗口、顶部扩窗、滚动绑定、锚点注册。 */
export function useTimelineWindow(deps: WindowDeps) {
  const uiStore = useUiStore();
  const stream = useAgentStream();
  const scrollEl = ref<HTMLElement | null>(null);
  const follow = useFollowMode();
  const pin = createBottomPin(() => scrollEl.value, {
    isLocked: () => performance.now() < uiStore.jumpLockUntil,
    release: () => uiStore.releaseJumpLock(),
    isFollowing: () => follow.pinnedRef.value === true,
    whenReady: () => waitForLatestReady(3000),
  });
  deps.nav.setBottomSettler(() => pin.forceToBottom());
  const paneVisible = ref(true);
  const setPaneVisible = (v: boolean): void => {
    paneVisible.value = v;
  };
  const readingWindow = ref(false);
  const setReadingWindow = (v: boolean): void => {
    readingWindow.value = v;
  };
  const clearReadingWindow = (): void => {
    readingWindow.value = false;
  };
  const transcriptRunning = computed(() => stream.isGenerating && !readingWindow.value);
  const hiddenAbove = ref(0);
  const visibleHistoryEntries = computed<TimelineEntry[]>(() => deps.historyEntries.value.slice(hiddenAbove.value));
  function weightOfItem(_e: TimelineEntry): number {
    // 主链纯 V2：Live 条恒为 1，不再读轮 steps。
    return 1;
  }
  function resetMountWindow(): void {
    if (isP4SubOn('window', null, deps.need02Flags)) {
      hiddenAbove.value = hiddenAboveByWeight(deps.timelineItems.value.length);
    } else hiddenAbove.value = Math.max(0, deps.timelineItems.value.length - INITIAL_MOUNT);
  }
  function ensureMountWindow(): void {
    resetMountWindow();
    requestAnimationFrame(() => {
      if (!follow.pinnedRef.value || !paneVisible.value) return;
      hiddenAbove.value = Math.max(0, deps.timelineItems.value.length - WINDOW_MIN);
      pin.forceToBottom();
    });
  }
  function growWindowTop(step = STEP): boolean {
    if (hiddenAbove.value <= 0) return false;
    if (isP4SubOn('window', null, deps.need02Flags)) {
      const items = deps.timelineItems.value;
      let acc = 0;
      let n = 0;
      for (let i = hiddenAbove.value - 1; i >= 0 && acc < step; i--) {
        acc += weightOfItem(items[i] as TimelineEntry);
        n++;
      }
      hiddenAbove.value = Math.max(0, hiddenAbove.value - Math.max(1, n));
      return true;
    }
    hiddenAbove.value = Math.max(0, hiddenAbove.value - step);
    return true;
  }
  function anchorPrepend(el: HTMLElement | null, beforeHeight: number): void {
    if (!el) return;
    try {
      const delta = el.scrollHeight - beforeHeight;
      if (delta > 0) el.scrollTop += delta;
    } catch (e) {
      console.warn('[timeline:window] anchor prepend failed:', e);
    }
  }
  async function handleTopReach(loadOlder: () => void | Promise<void>): Promise<void> {
    if (!paneVisible.value) return;
    if (growWindowTop()) return;
    const el = scrollEl.value;
    const before = el ? el.scrollHeight : 0;
    await loadOlder();
    await nextTick();
    anchorPrepend(el, before);
  }
  function expandTopWithAnchor(step = STEP): boolean {
    const el = scrollEl.value;
    const before = el ? el.scrollHeight : 0;
    if (!growWindowTop(step)) return false;
    void nextTick(() => {
      anchorPrepend(scrollEl.value, before);
    });
    return true;
  }
  const SCROLL_IDLE_MS = 120;
  const MAX_GROW_PER_REACH = 3;
  let scrollRaf = 0;
  let topGrowAt = 0;
  let growThisReach = 0;
  function onTranscriptScroll(): void {
    if (scrollRaf) return;
    scrollRaf = requestAnimationFrame(() => {
      scrollRaf = 0;
      const el = scrollEl.value;
      if (!el || !paneVisible.value) return;
      const distanceFromBottom = el.scrollHeight - el.scrollTop - el.clientHeight;
      const pinnedNow = distanceFromBottom <= PIN_TOLERANCE_PX;
      // 交接期摘要插入/正文收缩会短暂改变几何，不能用距离判据解除跟随（用户在交接结束时还要回底）。
      // 交接锁只挡这条几何路径；用户主动 wheel/touch/keydown 仍经 bindUserScroll 立即解锁。
      if (pinnedNow !== follow.pinnedRef.value && !uiStore.handoffLocked) {
        if (pinnedNow) {
          follow.ingest(distanceFromBottom, 'unknown');
          clearReadingWindow();
        } else follow.releaseFollow();
      }
      if (!isNearTop(el.scrollTop)) {
        growThisReach = 0;
        return;
      }
      if (growThisReach >= MAX_GROW_PER_REACH) return;
      const now = performance.now();
      if (now - topGrowAt < SCROLL_IDLE_MS) return;
      topGrowAt = now;
      if (expandTopWithAnchor()) growThisReach++;
    });
  }
  function bindScrollWindow(): void {
    const el = scrollEl.value;
    if (!el) return;
    el.addEventListener('scroll', onTranscriptScroll, { passive: true });
  }
  function unbindScrollWindow(): void {
    const el = scrollEl.value;
    if (!el) return;
    try {
      el.removeEventListener('scroll', onTranscriptScroll);
    } catch (e) {
      console.warn('[timeline:window] unbind scroll failed:', e);
    }
    if (scrollRaf) cancelAnimationFrame(scrollRaf);
    scrollRaf = 0;
  }
  function setAnchor(key: string) {
    return (el: Element | ComponentPublicInstance | null) => {
      try {
        if (el instanceof HTMLElement) deps.nav.register(key, el);
        else deps.nav.unregister(key);
      } catch (e) {
        console.warn('[timeline:window] anchor failed:', e);
      }
    };
  }
  return {
    scrollEl,
    follow,
    pin,
    paneVisible,
    setPaneVisible,
    readingWindow,
    setReadingWindow,
    clearReadingWindow,
    transcriptRunning,
    hiddenAbove,
    visibleHistoryEntries,
    resetMountWindow,
    ensureMountWindow,
    growWindowTop,
    anchorPrepend,
    handleTopReach,
    expandTopWithAnchor,
    onTranscriptScroll,
    bindScrollWindow,
    unbindScrollWindow,
    setAnchor,
  };
}
export type TimelineWindow = ReturnType<typeof useTimelineWindow>;
