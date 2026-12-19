import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { ref } from 'vue';

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const orig = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...orig, getHostBridge: () => ({}) as never, getBridgeTransport: () => ({}) as never };
});

import type { TurnSummary } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { roleplayTimelineSource, useSpaceTimelineSource } from './timelineDataSource';

function makeSummary(turnId: string): TurnSummary {
  return {
    turnId,
    turnSeq: 1,
    iterEnd: 1,
    userPreview: `${turnId} 预览`,
    finalPreview: `${turnId} 正文`,
    blocks: 1,
    tools: 0,
    failed: 0,
    durationMs: 1,
    chars: 3,
    status: 'ok',
    lastRequestId: `req-${turnId}`,
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-01T00:00:00Z',
    anchorKey: turnId,
  } as unknown as TurnSummary;
}

beforeEach(() => {
  setActivePinia(createPinia());
});

describe('时间线渲染数据源', () => {
  it('工作区源的摘要流与块回读对齐 workspaceStore', async () => {
    const workspace = useWorkspaceStore();
    workspace.timelineSummaries = [makeSummary('turn-workspace')];
    const readSpy = vi.spyOn(workspace, 'getBlockContents').mockResolvedValue({ items: {}, missing: [] });

    const source = useSpaceTimelineSource();

    expect(source.timelineSummaries.value).toEqual(workspace.timelineSummaries);
    expect(source.historyActions).toBe(true);
    await source.getBlockContents(['block-workspace']);
    expect(readSpy).toHaveBeenCalledWith(['block-workspace']);
  });

  it('角色扮演源注入摘要与块回读，且不写工作区字段、不触编码库回读', async () => {
    const workspace = useWorkspaceStore();
    workspace.activeWorkspaceId = 'workspace-fixed';
    workspace.activeSessionId = 'session-fixed';
    const beforeSummaries = [...workspace.timelineSummaries];
    const codingReadSpy = vi.spyOn(workspace, 'getBlockContents');

    const summaries = ref([makeSummary('turn-roleplay')]);
    const readBlocks = vi.fn().mockResolvedValue({
      items: { 'block-roleplay': { blockId: 'block-roleplay', markdown: '# 角色扮演正文', preview: '角色扮演正文' } },
      missing: [],
    });
    const source = roleplayTimelineSource({ summaries, getBlockContents: readBlocks });

    expect(source.timelineSummaries.value).toEqual(summaries.value);
    expect(source.historyActions).toBe(false);
    const result = await source.getBlockContents(['block-roleplay']);
    expect(result.items['block-roleplay']?.markdown).toBe('# 角色扮演正文');
    expect(readBlocks).toHaveBeenCalledWith(['block-roleplay']);
    expect(codingReadSpy).not.toHaveBeenCalled();
    expect(workspace.activeWorkspaceId).toBe('workspace-fixed');
    expect(workspace.activeSessionId).toBe('session-fixed');
    expect(workspace.timelineSummaries).toEqual(beforeSummaries);
  });

  it('角色扮演源默认返回空集合，不伪造数据', async () => {
    const workspace = useWorkspaceStore();
    const codingReadSpy = vi.spyOn(workspace, 'getBlockContents');

    const source = roleplayTimelineSource();

    expect(source.timelineSummaries.value).toEqual([]);
    expect(await source.getBlockContents(['any'])).toEqual({ items: {}, missing: [] });
    expect(codingReadSpy).not.toHaveBeenCalled();
  });
});
