/** 历史区正文就绪注册表：单轮/锚点/末轮/全量等待与超时放行。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import { nextTick } from 'vue';
import { createPinia, setActivePinia } from 'pinia';
import {
  clearReadyRegistry,
  registerAnchorTurn,
  registerTurnBox,
  waitForAnchorReady,
  waitForLatestReady,
  waitForTurnReady,
  waitAllReady,
} from './timelineReadyRegistry';

const mocks = vi.hoisted(() => ({
  getBlockContents: vi.fn(),
  blockCache: {} as Record<string, unknown>,
}));

vi.mock('@/stores/workspaceStore', () => ({
  useWorkspaceStore: () => ({
    getBlockContents: mocks.getBlockContents,
    getTurnBlockIds: vi.fn(async () => []),
    getToolResult: vi.fn(async () => null),
    activeWorkspaceId: 'ws-test',
    activeSessionId: 'sess-test',
    get blockContentsCache() {
      return mocks.blockCache;
    },
    set blockContentsCache(value: Record<string, unknown>) {
      mocks.blockCache = value;
    },
  }),
}));

vi.mock('@features/agent/composables/useTimelineNav', () => ({
  useTimelineNav: () => ({ register: vi.fn(), unregister: vi.fn() }),
}));

import TimelineSummarySection from '@features/session/components/TimelineSummarySection.vue';
import type { TurnSummary } from '@shared/bridge/hostBridge';

function fakeBox(ready: () => boolean) {
  return {
    get isFinalReady() {
      return ready();
    },
    get isFinalLoading() {
      return !ready();
    },
    hasFinalBlock: { value: true },
    finalMarkdown: { value: ready() ? '全文' : '' },
    reloadFinal: async () => undefined,
  };
}

function summary(over: Partial<TurnSummary> = {}): TurnSummary {
  return {
    turnId: 'turn-ready-1',
    turnSeq: 1,
    iterEnd: 1,
    userPreview: '问题',
    finalBlockId: 'block-ready-1',
    finalPreview: '摘要',
    blocks: 1,
    tools: 0,
    failed: 0,
    durationMs: 100,
    chars: 10,
    status: 'completed',
    lastRequestId: 'req-ready-1',
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-01T00:00:00Z',
    anchorKey: 'turn-ready-1',
    ...over,
  } as TurnSummary;
}

beforeEach(() => {
  setActivePinia(createPinia());
  clearReadyRegistry();
  vi.clearAllMocks();
  mocks.blockCache = {};
  mocks.getBlockContents.mockResolvedValue({ items: {}, missing: [] });
});

describe('正文就绪等待', () => {
  it('已就绪单轮立即返回就绪', async () => {
    registerTurnBox(
      'turn-a',
      fakeBox(() => true)
    );
    await expect(waitForTurnReady('turn-a', 500)).resolves.toBe(true);
  });

  it('未就绪轮在全文到位后返回就绪且不串轮', async () => {
    let readyA = false;
    registerTurnBox(
      'turn-a',
      fakeBox(() => readyA)
    );
    registerTurnBox(
      'turn-b',
      fakeBox(() => true)
    );
    const pending = waitForTurnReady('turn-a', 2000);
    setTimeout(() => {
      readyA = true;
    }, 80);
    await expect(pending).resolves.toBe(true);
    await expect(waitForTurnReady('turn-b', 500)).resolves.toBe(true);
  });

  it('未注册轮次与紧凑轮立即就绪', async () => {
    await expect(waitForTurnReady('no-such-turn', 500)).resolves.toBe(true);
    await expect(waitForAnchorReady('unknown-key', 500)).resolves.toBe(true);
  });

  it('超时返回未就绪且不抛错', async () => {
    registerTurnBox(
      'turn-slow',
      fakeBox(() => false)
    );
    await expect(waitForTurnReady('turn-slow', 120)).resolves.toBe(false);
  });

  it('signal 中止后立即返回未就绪', async () => {
    registerTurnBox(
      'turn-slow',
      fakeBox(() => false)
    );
    const controller = new AbortController();
    const pending = waitForTurnReady('turn-slow', 5000, controller.signal);
    setTimeout(() => controller.abort(), 60);
    await expect(pending).resolves.toBe(false);
  });

  it('按锚点等对应轮、按末轮等最后登记轮', async () => {
    let ready = false;
    registerTurnBox(
      'turn-a',
      fakeBox(() => ready)
    );
    registerAnchorTurn('block-a', 'turn-a');
    registerAnchorTurn('turn-a', 'turn-a');
    const byAnchor = waitForAnchorReady('block-a', 2000);
    const byLatest = waitForLatestReady(2000);
    setTimeout(() => {
      ready = true;
    }, 80);
    await expect(byAnchor).resolves.toBe(true);
    await expect(byLatest).resolves.toBe(true);
  });

  it('全量等待在全部就绪后返回，卸载注销后不误判未就绪', async () => {
    let readyB = false;
    registerTurnBox(
      'turn-a',
      fakeBox(() => true)
    );
    registerTurnBox(
      'turn-b',
      fakeBox(() => readyB)
    );
    const all = waitAllReady(2000);
    setTimeout(() => {
      readyB = true;
    }, 80);
    await expect(all).resolves.toBe(true);
    registerTurnBox(
      'turn-b',
      fakeBox(() => false)
    );
    registerTurnBox('turn-b', null);
    await expect(waitAllReady(500)).resolves.toBe(true);
    await expect(waitForTurnReady('turn-b', 500)).resolves.toBe(true);
  });

  it('清表后等待立即就绪', async () => {
    registerTurnBox(
      'turn-a',
      fakeBox(() => false)
    );
    clearReadyRegistry();
    await expect(waitForTurnReady('turn-a', 500)).resolves.toBe(true);
    await expect(waitForLatestReady(500)).resolves.toBe(true);
  });
});

describe('摘要区挂载登记与批量预热', () => {
  it('子盒全文到位后可按轮等到就绪', async () => {
    mocks.getBlockContents.mockResolvedValue({
      items: {
        'block-ready-1': {
          blockId: 'block-ready-1',
          kind: 'text',
          tag: 'final',
          markdown: '# 全文已就绪',
          preview: '摘要',
          truncated: false,
        },
      },
      missing: [],
    });
    mount(TimelineSummarySection, {
      props: { summaries: [summary()] },
      global: { plugins: [createPinia()] },
    });
    await nextTick();
    await nextTick();
    await expect(waitForTurnReady('turn-ready-1', 2000)).resolves.toBe(true);
    expect(mocks.getBlockContents).toHaveBeenCalledWith(['block-ready-1']);
  });

  it('正文加载失败的轮次落定为就绪不卡等待', async () => {
    mocks.getBlockContents.mockRejectedValue(new Error('load failed'));
    mount(TimelineSummarySection, {
      props: { summaries: [summary()] },
      global: { plugins: [createPinia()] },
    });
    await nextTick();
    await nextTick();
    await new Promise((r) => setTimeout(r, 60));
    await expect(waitForTurnReady('turn-ready-1', 2000)).resolves.toBe(true);
  });
});
