/** 同会话刷新保留旧视图与正文缓存（导航加载仍预清防串会话）。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import type { TimelineBlockContent, TurnSummary } from '@shared/bridge/hostBridge';

const { bridgeMock } = vi.hoisted(() => ({
  bridgeMock: {
    getTimelineSummary: vi.fn(),
  },
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => bridgeMock };
});

import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSessionStore } from '@/stores/sessionStore';

const WID = 'ws-refresh-spec';
const SID = 'sess-refresh-main';

function turnSummary(over: Partial<TurnSummary> = {}): TurnSummary {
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

function blockContent(markdown: string): TimelineBlockContent {
  return {
    blockId: 'block-history-1',
    kind: 'text',
    tag: 'final',
    markdown,
    preview: '历史摘要',
    truncated: false,
  } as TimelineBlockContent;
}

function seedStore() {
  const ws = useWorkspaceStore();
  ws.activeWorkspaceId = WID;
  ws.activeSessionId = SID;
  useSessionStore().syncActive(SID);
  return ws;
}

beforeEach(() => {
  setActivePinia(createPinia());
  vi.clearAllMocks();
  bridgeMock.getTimelineSummary.mockResolvedValue({ ok: true, data: [] });
});

describe('同会话刷新保留旧视图', () => {
  it('refreshKeepsSummariesAndCacheUntilAtomicReplace', async () => {
    const ws = seedStore();
    const kept = [turnSummary(), turnSummary({ turnId: 'turn-history-2', anchorKey: 'turn-history-2' })];
    ws.timelineSummaries = kept;
    ws.blockContentsCache = { 'block-history-1': blockContent('# 历史全文') };

    let resolveSummary!: (value: { ok: boolean; data: TurnSummary[] }) => void;
    bridgeMock.getTimelineSummary.mockImplementation(
      () =>
        new Promise<{ ok: boolean; data: TurnSummary[] }>((resolve) => {
          resolveSummary = resolve;
        })
    );

    const pending = ws.loadSessionMessages(SID, { preserveBudget: true });
    await Promise.resolve();
    await Promise.resolve();
    expect(ws.timelineSummaries).toEqual(kept);
    expect(ws.blockContentsCache['block-history-1']?.markdown).toBe('# 历史全文');

    const next = [turnSummary({ turnId: 'turn-history-1' }), turnSummary({ turnId: 'turn-history-3', anchorKey: 'turn-history-3' })];
    resolveSummary({ ok: true, data: next });
    await pending;
    expect(ws.timelineSummaries).toEqual(next);
    expect(ws.blockContentsCache['block-history-1']?.markdown).toBe('# 历史全文');
  });

  it('refreshKeepsOldViewOnFailedResponse', async () => {
    const ws = seedStore();
    const kept = [turnSummary()];
    ws.timelineSummaries = kept;
    ws.blockContentsCache = { 'block-history-1': blockContent('# 历史全文') };
    bridgeMock.getTimelineSummary.mockResolvedValue({ ok: false });

    await ws.loadSessionMessages(SID, { preserveBudget: true });

    expect(ws.timelineSummaries).toEqual(kept);
    expect(ws.blockContentsCache['block-history-1']?.markdown).toBe('# 历史全文');
  });

  it('navigationLoadClearsCachesAndSummariesSynchronously', async () => {
    const ws = seedStore();
    ws.timelineSummaries = [turnSummary()];
    ws.blockContentsCache = { 'block-history-1': blockContent('# 历史全文') };
    const sessionStore = useSessionStore();
    const nav = sessionStore.beginSelect(SID);
    ws.activeSessionId = SID;

    let resolveSummary!: (value: { ok: boolean; data: TurnSummary[] }) => void;
    bridgeMock.getTimelineSummary.mockImplementation(
      () =>
        new Promise<{ ok: boolean; data: TurnSummary[] }>((resolve) => {
          resolveSummary = resolve;
        })
    );

    const pending = ws.loadSessionMessages(SID, { epoch: nav.epoch, signal: nav.signal, preserveBudget: true });
    await Promise.resolve();
    expect(ws.timelineSummaries).toEqual([]);
    expect(ws.blockContentsCache).toEqual({});

    resolveSummary({ ok: true, data: [] });
    await pending;
    expect(ws.timelineSummaries).toEqual([]);
  });
});
