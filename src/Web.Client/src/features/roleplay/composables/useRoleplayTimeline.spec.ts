import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { activeSessionId, activeWorkspaceId } from '@features/agent/stores/model';

const mocks = vi.hoisted(() => ({
  space: { activeSessionId: 'rp_a' },
  bridge: { getTimelineSummary: vi.fn(), getBlockContents: vi.fn() },
}));

vi.mock('@/stores/spaceStore', () => ({ useSpaceStore: () => mocks.space }));
vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => mocks.bridge };
});

import { useRoleplayTimeline } from './useRoleplayTimeline';

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));
const summary = (id: string) => ({ turnId: id, turnSeq: 1, finalPreview: id });

beforeEach(() => {
  setActivePinia(createPinia());
  vi.clearAllMocks();
  mocks.space.activeSessionId = 'rp_a';
  activeSessionId.value = 'coding-session';
  activeWorkspaceId.value = 'ws-coding';
  mocks.bridge.getTimelineSummary.mockImplementation(async (_workspace: string, id: string) => ({
    ok: true,
    data: [summary(id)],
  }));
  mocks.bridge.getBlockContents.mockResolvedValue({ ok: true, data: { items: {}, missing: [] } });
});

describe('角色扮演时间线数据源', () => {
  it('按独立会话 ID 读取摘要和块，不触碰 coding 身份', async () => {
    const workspace = useWorkspaceStore();
    workspace.activeWorkspaceId = 'ws-coding';
    workspace.activeSessionId = 'coding-session';
    const timeline = useRoleplayTimeline();
    await flush();
    expect(mocks.bridge.getTimelineSummary).toHaveBeenCalledWith('', 'rp_a');
    expect(timeline.summaries.value[0]?.turnId).toBe('rp_a');

    await timeline.getBlockContents(['block-a']);
    expect(mocks.bridge.getBlockContents).toHaveBeenCalledWith('', 'rp_a', ['block-a']);
    mocks.space.activeSessionId = 'rp_b';
    await timeline.reload();
    await flush();
    expect(mocks.bridge.getTimelineSummary).toHaveBeenCalledWith('', 'rp_b');
    expect(workspace.activeWorkspaceId).toBe('ws-coding');
    expect(workspace.activeSessionId).toBe('coding-session');
    expect(activeWorkspaceId.value).toBe('ws-coding');
    expect(activeSessionId.value).toBe('coding-session');
  });

  it('读取失败返回空集合或 missing，不降级到 coding 源', async () => {
    mocks.bridge.getTimelineSummary.mockRejectedValue(new Error('offline'));
    mocks.bridge.getBlockContents.mockRejectedValue(new Error('offline'));
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const timeline = useRoleplayTimeline();
    await flush();
    expect(timeline.summaries.value).toEqual([]);
    expect(await timeline.getBlockContents(['block-missing'])).toEqual({ items: {}, missing: ['block-missing'] });
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });
});
