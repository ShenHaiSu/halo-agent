/** 目录跳转：等就绪后落位、跳后校正、末条分流、连点只认最后一次。 */
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createTimelineNav } from './useTimelineNav';

function stubRect(el: HTMLElement, getTop: (el: HTMLElement) => number): void {
  Object.defineProperty(el, 'rectTop', {
    value: 0,
    writable: true,
    configurable: true,
  });
  el.getBoundingClientRect = () =>
    ({
      top: getTop(el),
      left: 0,
      right: 0,
      bottom: 0,
      width: 0,
      height: 0,
      x: 0,
      y: getTop(el),
      toJSON: () => ({}),
    }) as DOMRect;
}

function makeBox(scrollTop = 0, scrollHeight = 2000, clientHeight = 400) {
  const box = document.createElement('div');
  Object.defineProperties(box, {
    scrollTop: { value: scrollTop, writable: true, configurable: true },
    scrollHeight: { value: scrollHeight, configurable: true },
    clientHeight: { value: clientHeight, configurable: true },
  });
  const calls: Array<{ top: number; behavior?: string }> = [];
  const fake = box as unknown as { scrollTo: (o: { top: number; behavior?: string }) => void };
  fake.scrollTo = (o) => {
    calls.push(o);
    box.scrollTop = o.top;
  };
  stubRect(box, () => 0);
  return { box, calls };
}

afterEach(() => {
  vi.restoreAllMocks();
});

describe('目录跳转稳定校正', () => {
  it('目标就绪后才落位', async () => {
    const nav = createTimelineNav();
    const { box, calls } = makeBox();
    const target = document.createElement('div');
    stubRect(target, () => 500);
    nav.setContainer(box);
    nav.register('dest', target);
    nav.setOrder(['dest']);
    let release!: (v: boolean) => void;
    const gate = new Promise<boolean>((resolve) => {
      release = resolve;
    });
    const pending = nav.scrollToAnchor('dest', {
      behavior: 'auto',
      ensureMounted: () => gate,
      highlight: false,
    });
    await new Promise((r) => setTimeout(r, 30));
    expect(calls).toHaveLength(0);
    release(true);
    const ok = await pending;
    expect(ok).toBe(true);
    expect(calls.length).toBeGreaterThan(0);
    expect(calls[0].top).toBeCloseTo(488, 0);
  });

  it('落定后高度变化时补正落点', async () => {
    const nav = createTimelineNav();
    const { box, calls } = makeBox(0, 4000, 400);
    const target = document.createElement('div');
    let topNow = 1200;
    // 桩几何：容器顶固定 0，目标视口坐标随滚动反向变化（scrollTop 增，视口 top 减）。
    stubRect(target, () => topNow - box.scrollTop);
    nav.setContainer(box);
    nav.register('dest', target);
    nav.setOrder(['dest']);
    const fakeBox = box as unknown as { scrollTo: (o: { top: number; behavior?: string }) => void };
    const origScrollTo = fakeBox.scrollTo;
    let shifted = false;
    fakeBox.scrollTo = (o) => {
      origScrollTo(o);
      if (!shifted) {
        shifted = true;
        // 首次平滑落位后正文增高：目标相对容器顶部的视口坐标由 1200 变为 1290（下移 90px）。
        topNow = 1290;
      }
    };
    const ok = await nav.scrollToAnchor('dest', { behavior: 'auto', highlight: false });
    expect(ok).toBe(true);
    expect(calls.length).toBeGreaterThanOrEqual(2);
    expect(calls[calls.length - 1].behavior).toBe('auto');
    // 首落位 1188（1200-12）；校正再补 90px 漂移 → 1278。
    expect(box.scrollTop).toBeCloseTo(1278, 0);
  });

  it('末条正文锚点分流到滚底收敛入口', async () => {
    const nav = createTimelineNav();
    const { box } = makeBox();
    const last = document.createElement('div');
    nav.setContainer(box);
    nav.register('a', document.createElement('div'));
    nav.register('last-final', last);
    nav.setOrder(['a', 'last-final']);
    const settler = vi.fn();
    nav.setBottomSettler(settler);
    const ok = await nav.scrollToAnchor('last-final', { behavior: 'smooth', highlight: false });
    expect(ok).toBe(true);
    expect(settler).toHaveBeenCalledTimes(1);
  });

  it('中间锚点不走滚底分流', async () => {
    const nav = createTimelineNav();
    const { box, calls } = makeBox();
    const mid = document.createElement('div');
    stubRect(mid, () => 300);
    nav.setContainer(box);
    nav.register('mid', mid);
    nav.register('last-final', document.createElement('div'));
    nav.setOrder(['mid', 'last-final']);
    const settler = vi.fn();
    nav.setBottomSettler(settler);
    const ok = await nav.scrollToAnchor('mid', { behavior: 'auto', highlight: false });
    expect(ok).toBe(true);
    expect(settler).not.toHaveBeenCalled();
    expect(calls.length).toBeGreaterThan(0);
  });

  it('快速连点仅最后一次生效', async () => {
    const nav = createTimelineNav();
    const { box, calls } = makeBox();
    const a = document.createElement('div');
    const b = document.createElement('div');
    stubRect(a, () => 200);
    stubRect(b, () => 800);
    nav.setContainer(box);
    nav.register('a', a);
    nav.register('b', b);
    nav.setOrder(['a', 'b']);
    let releaseFirst!: (v: boolean) => void;
    const gate = new Promise<boolean>((resolve) => {
      releaseFirst = resolve;
    });
    const first = nav.scrollToAnchor('a', { ensureMounted: () => gate, behavior: 'auto', highlight: false });
    const second = nav.scrollToAnchor('b', { behavior: 'auto', highlight: false });
    releaseFirst(true);
    const [r1, r2] = await Promise.all([first, second]);
    expect(r1).toBe(false);
    expect(r2).toBe(true);
    expect(calls.some((c) => Math.abs(c.top - 788) < 1)).toBe(true);
  });
});
