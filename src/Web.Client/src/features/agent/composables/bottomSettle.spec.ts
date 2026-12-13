/** 显式滚底稳定收敛：就绪后落位、过期作废、锁期不抢、超时放行。 */
import { describe, expect, it, vi } from 'vitest';
import { createBottomPin, createTimelineNav } from './useTimelineNav';

function fakeEl(scrollTop = 0, scrollHeight = 1000) {
  return {
    scrollHeight,
    clientHeight: 400,
    scrollTop,
    addEventListener() {},
    removeEventListener() {},
  };
}

function nextFrames(): Promise<void> {
  return new Promise<void>((resolve) => {
    requestAnimationFrame(() => requestAnimationFrame(() => resolve()));
  });
}

async function flushSettle(): Promise<void> {
  await nextFrames();
  await new Promise((r) => setTimeout(r, 120));
  await nextFrames();
}

describe('显式滚底稳定收敛', () => {
  it('就绪延迟后才落位到底部', async () => {
    const el = fakeEl(100);
    let releaseReady!: () => void;
    const ready = new Promise<void>((resolve) => {
      releaseReady = resolve;
    });
    const pin = createBottomPin(() => el as unknown as HTMLElement, {
      isLocked: () => false,
      release: () => undefined,
      isFollowing: () => true,
      whenReady: () => ready,
    });
    pin.forceToBottom();
    await new Promise((r) => setTimeout(r, 40));
    expect(el.scrollTop).toBe(100);
    releaseReady();
    await flushSettle();
    expect(el.scrollTop).toBe(600);
  });

  it('新一次滚底使旧收敛序列作废', async () => {
    const el = fakeEl(100);
    const releases: Array<() => void> = [];
    const pin = createBottomPin(() => el as unknown as HTMLElement, {
      isLocked: () => false,
      release: () => undefined,
      isFollowing: () => true,
      whenReady: () =>
        new Promise<void>((resolve) => {
          releases.push(resolve);
        }),
    });
    pin.forceToBottom();
    pin.forceToBottom();
    releases[0]();
    await new Promise((r) => setTimeout(r, 40));
    expect(el.scrollTop).toBe(100);
    releases[1]();
    await flushSettle();
    expect(el.scrollTop).toBe(600);
  });

  it('取消定时后过期序列不再落位', async () => {
    const el = fakeEl(100);
    const pin = createBottomPin(() => el as unknown as HTMLElement, {
      isLocked: () => false,
      release: () => undefined,
      isFollowing: () => true,
      whenReady: async () => undefined,
    });
    pin.forceToBottom();
    pin.cancelScheduled();
    await flushSettle();
    expect(el.scrollTop).toBe(100);
  });

  it('锁期强制收敛不滚动，解锁后新触发可落位', async () => {
    const el = fakeEl(100);
    let locked = true;
    const pin = createBottomPin(() => el as unknown as HTMLElement, {
      isLocked: () => locked,
      release: () => undefined,
      isFollowing: () => true,
      whenReady: async () => undefined,
    });
    pin.forceToBottom();
    await flushSettle();
    expect(el.scrollTop).toBe(100);
    locked = false;
    pin.forceToBottom();
    await flushSettle();
    expect(el.scrollTop).toBe(600);
  });

  it('未注入就绪等待时强制路径同步直达底部', () => {
    const el = fakeEl(100);
    const pin = createBottomPin(() => el as unknown as HTMLElement, {
      isLocked: () => false,
      release: () => undefined,
      isFollowing: () => false,
    });
    pin.forceToBottom();
    expect(el.scrollTop).toBe(600);
  });

  it('就绪等待永不返回时按上限放行落位', async () => {
    vi.useFakeTimers();
    try {
      const el = fakeEl(100);
      const pin = createBottomPin(() => el as unknown as HTMLElement, {
        isLocked: () => false,
        release: () => undefined,
        isFollowing: () => true,
        whenReady: () => new Promise<unknown>(() => undefined),
      });
      pin.forceToBottom();
      await vi.advanceTimersByTimeAsync(3000);
      await vi.advanceTimersByTimeAsync(400);
      expect(el.scrollTop).toBe(600);
    } finally {
      vi.useRealTimers();
    }
  });

  it('导航置底在回填后转调稳定收敛入口', () => {
    const fired = vi.fn();
    const nav = createTimelineNav();
    nav.setBottomSettler(fired);
    nav.scrollToBottom();
    expect(fired).toHaveBeenCalledTimes(1);
  });

  it('导航置底未回填时退化为现高直滚', () => {
    const nav = createTimelineNav();
    const container = document.createElement('div');
    Object.defineProperty(container, 'scrollHeight', { value: 888, configurable: true });
    nav.setContainer(container);
    nav.scrollToBottom();
    expect(container.scrollTop).toBe(888);
  });
});
