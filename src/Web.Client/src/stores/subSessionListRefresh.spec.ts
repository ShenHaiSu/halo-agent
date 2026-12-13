/** 子会话列表保鲜单测：三源事件命中、单飞去重、失败保留旧表、过期响应不覆盖新父会话。 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import type { SessionMetadata } from '@shared/bridge/hostBridge';

// 事件总线为模块级单例：每个用例用独立 Pinia 重建 store，但订阅只绑一次，
// 故事件用例统一观测桥层 getSubSessions 调用次数而非 spy store action（action 内部直调不走代理）。
let boundSub: ReturnType<typeof useSubSessionStore> | null = null;

const bridgeStub = {
  getSubSessions: vi.fn(async () => ({ ok: true as const, data: [] as SessionMetadata[] })),
};

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => bridgeStub };
});

import { haloEventBus } from '@shared/bridge/hostBridge';

import { useSubSessionStore } from '@/stores/subSessionStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';

function makeSub(id: string): SessionMetadata {
  return {
    id,
    workspaceId: 'ws_test',
    sessionHash: 'hash_test',
    title: `标题-${id}`,
    messageCount: 1,
    totalInputTokens: 0,
    totalOutputTokens: 0,
    totalCachedTokens: 0,
    isPinned: false,
    createdAtUtc: '2026-01-01T10:00:00.000Z',
    updatedAtUtc: '2026-01-01T10:00:00.000Z',
    subLabel: `标签-${id}`,
    subStatus: 'succeeded',
    taskPrompt: `任务-${id}`,
  };
}

function flush(): Promise<void> {
  return new Promise((r) => setTimeout(r, 20));
}

describe('子会话列表保鲜', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    bridgeStub.getSubSessions.mockReset().mockResolvedValue({ ok: true as const, data: [] as SessionMetadata[] });
    const ws = useWorkspaceStore();
    ws.activeWorkspaceId = 'ws_test';
    ws.activeSessionId = 'sess_parent_a';
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  function emitTurn(kind: string, sessionId?: string) {
    haloEventBus.emitLocal('agent:turn-event', { sessionId, kind, payload: {} });
  }

  function bindOnce(sub: ReturnType<typeof useSubSessionStore>) {
    if (!boundSub) {
      sub.bindListEvents();
      boundSub = sub;
    }
    return boundSub;
  }

  it('三类事件命中当前父会话时刷新，其余 kind 不刷', async () => {
    const sub = bindOnce(useSubSessionStore());
    sub.mode = 'main';
    sub.parentId = '';

    emitTurn('SubAgentsStarted', 'sess_parent_a');
    await flush();
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(1);
    expect(bridgeStub.getSubSessions.mock.calls[0]).toEqual(['ws_test', 'sess_parent_a']);

    emitTurn('SubAgentsBarrier', 'sess_parent_a');
    emitTurn('SubAgentsBarrierTimeout', 'sess_parent_a');
    await flush();
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(1);

    emitTurn('SubAgentsBarrierReleased', 'sess_parent_a');
    await flush();
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(2);
  });

  it('异父事件与缺 sessionId 不刷（防串话）', async () => {
    const sub = bindOnce(useSubSessionStore());
    sub.mode = 'main';
    sub.parentId = '';

    emitTurn('SubAgentProgress', 'sess_other_parent');
    emitTurn('SubAgentProgress', undefined);
    await flush();
    expect(bridgeStub.getSubSessions).not.toHaveBeenCalled();
  });

  it('子会话模式命中父会话 parentId 才刷', async () => {
    const sub = bindOnce(useSubSessionStore());
    sub.mode = 'sub';
    sub.parentId = 'sess_parent_a';

    emitTurn('SubAgentProgress', 'sess_parent_a');
    await flush();
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(1);
    expect(bridgeStub.getSubSessions.mock.calls[0]).toEqual(['ws_test', 'sess_parent_a']);

    sub.mode = 'main';
    sub.parentId = '';
  });

  it('bindListEvents 幂等：重复绑定只订一次', async () => {
    const sub = bindOnce(useSubSessionStore());
    sub.mode = 'main';
    sub.parentId = '';
    sub.bindListEvents();
    sub.bindListEvents();

    emitTurn('SubAgentsStarted', 'sess_parent_a');
    await flush();
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(1);
  });

  it('单飞：刷新在途时连续 Progress 只发一次列表请求', async () => {
    const sub = useSubSessionStore();
    let release: ((v: { ok: true; data: SessionMetadata[] }) => void) | null = null;
    const pending = new Promise<{ ok: true; data: SessionMetadata[] }>((resolve) => {
      release = resolve;
    });
    bridgeStub.getSubSessions.mockImplementation(() => pending);

    const run = sub.refreshListSingleFlight('ws_test', 'sess_parent_a');
    const dup = sub.refreshListSingleFlight('ws_test', 'sess_parent_a');
    await dup;
    release!({ ok: true, data: [makeSub('sess_child_1')] });
    await run;
    expect(bridgeStub.getSubSessions).toHaveBeenCalledTimes(1);
    expect(sub.subs.map((s) => s.id)).toEqual(['sess_child_1']);
  });

  it('refreshList 失败保留旧表不清空', async () => {
    const sub = useSubSessionStore();
    sub.subs = [makeSub('sess_keep_me')];
    bridgeStub.getSubSessions.mockRejectedValue(new Error('bridge down'));
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);

    await sub.refreshList('ws_test', 'sess_parent_a');
    expect(sub.subs.map((s) => s.id)).toEqual(['sess_keep_me']);
    expect(warn).toHaveBeenCalled();
  });

  it('过期响应不覆盖新父会话列表', async () => {
    const sub = useSubSessionStore();
    let resolveA: ((v: { ok: true; data: SessionMetadata[] }) => void) | null = null;
    const pendingA = new Promise<{ ok: true; data: SessionMetadata[] }>((resolve) => {
      resolveA = resolve;
    });
    bridgeStub.getSubSessions.mockImplementation((async (_ws: string, parent: string) => {
      if (parent === 'sess_parent_a') return pendingA;
      return { ok: true as const, data: [makeSub('sess_child_b')] };
    }) as never);

    const runA = sub.refreshList('ws_test', 'sess_parent_a');
    await sub.refreshList('ws_test', 'sess_parent_b');
    resolveA!({ ok: true, data: [makeSub('sess_child_a_stale')] });
    await runA;

    expect(sub.subs.map((s) => s.id)).toEqual(['sess_child_b']);
  });
});
