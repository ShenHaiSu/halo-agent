/** 历史轮同步种子：正文块缓存命中即首帧全文，未命中走原异步链路。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import { nextTick } from 'vue';
import { createPinia, setActivePinia } from 'pinia';
import type { TurnSummary } from '@shared/bridge/hostBridge';

const mocks = vi.hoisted(() => ({
  getTurnBlockIds: vi.fn(async () => [] as string[]),
  getBlockContents: vi.fn(async () => ({ items: {}, missing: [] })),
  getToolResult: vi.fn(async () => null),
  registerAnchor: vi.fn(),
  unregisterAnchor: vi.fn(),
  blockCache: {} as Record<string, unknown>,
}));

vi.mock('@/stores/workspaceStore', () => ({
  useWorkspaceStore: () => ({
    getTurnBlockIds: mocks.getTurnBlockIds,
    getBlockContents: mocks.getBlockContents,
    getToolResult: mocks.getToolResult,
    get blockContentsCache() {
      return mocks.blockCache;
    },
    set blockContentsCache(value: Record<string, unknown>) {
      mocks.blockCache = value;
    },
  }),
}));

vi.mock('@features/agent/composables/useTimelineNav', () => ({
  useTimelineNav: () => ({
    register: mocks.registerAnchor,
    unregister: mocks.unregisterAnchor,
  }),
}));

import TimelineSummarySection from './TimelineSummarySection.vue';
import TimelineProcessBox from './TimelineProcessBox.vue';

function summary(over: Partial<TurnSummary> = {}): TurnSummary {
  return {
    turnId: 'turn-history-1',
    turnSeq: 1,
    iterEnd: 1,
    userPreview: '历史提问',
    finalBlockId: 'block-history-1',
    finalPreview: '历史摘要',
    blocks: 1,
    tools: 0,
    failed: 0,
    durationMs: 100,
    chars: 10,
    status: 'completed',
    lastRequestId: 'req-history-1',
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-01T00:00:00Z',
    anchorKey: 'turn-history-1',
    ...over,
  } as TurnSummary;
}

function cachedMarkdown(markdown: string, blockId: string): Record<string, unknown> {
  return {
    [blockId]: {
      blockId,
      kind: 'text',
      tag: 'final',
      markdown,
      preview: '历史摘要',
      truncated: false,
    },
  };
}

beforeEach(() => {
  setActivePinia(createPinia());
  vi.clearAllMocks();
  mocks.blockCache = {};
  mocks.getBlockContents.mockResolvedValue({ items: {}, missing: [] });
});

describe('历史轮同步种子', () => {
  it('historySeedFromCacheSkipsLoadingPlaceholder', async () => {
    mocks.blockCache = cachedMarkdown('# 历史全文', 'block-history-1');

    const wrapper = mount(TimelineSummarySection, {
      props: { summaries: [summary()] },
      global: { plugins: [createPinia()] },
    });
    await nextTick();
    await nextTick();

    const box = wrapper.findComponent(TimelineProcessBox);
    expect(box.props('initialMarkdown')).toBe('# 历史全文');
    expect(wrapper.find('[data-testid="timeline-final-loading-turn-history-1"]').exists()).toBe(false);
  });

  it('historySeedMissKeepsAsyncLoadingPath', async () => {
    const wrapper = mount(TimelineSummarySection, {
      props: { summaries: [summary()] },
      global: { plugins: [createPinia()] },
    });
    await nextTick();
    await nextTick();

    const box = wrapper.findComponent(TimelineProcessBox);
    expect(box.props('initialMarkdown')).toBe('');
  });

  it('handoffSeedStillWinsForLatestTurn', async () => {
    mocks.blockCache = cachedMarkdown('# 旧缓存全文', 'block-history-2');
    const summaries = [
      summary({ turnId: 'turn-history-1', turnSeq: 1, finalBlockId: 'block-history-1', anchorKey: 'turn-history-1' }),
      summary({
        turnId: 'turn-history-2',
        turnSeq: 2,
        finalBlockId: 'block-history-2',
        anchorKey: 'turn-history-2',
      }),
    ];

    const wrapper = mount(TimelineSummarySection, {
      props: { summaries, handoffActive: true, handoffFinalText: '# 交接正文' },
      global: { plugins: [createPinia()] },
    });
    await nextTick();
    await nextTick();

    const boxes = wrapper.findAllComponents(TimelineProcessBox);
    expect(boxes).toHaveLength(2);
    expect(boxes[1].props('initialMarkdown')).toBe('# 交接正文');
    expect(boxes[0].props('initialMarkdown')).toBe('');
  });
});
