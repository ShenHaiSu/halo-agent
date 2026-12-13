/** 发送成功后静默确认回归（业务语义命名）。 */
import { beforeEach, afterEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

vi.mock('@shared/bridge/api/agent', () => ({
  startAgentTurn: vi.fn(),
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const orig = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...orig,
    getBridgeTransport: () => ({}) as never,
  };
});

import { startAgentTurn } from '@shared/bridge/api/agent';
import { useAgentTurn } from '@features/agent/stores/useAgentTurn';
import { registerAgentRuntimeContext } from '@features/agent/stores/runtime';
import {
  activeSessionId,
  activeWorkspaceId,
  ensureTurn,
  setActiveSessionId,
  setActiveWorkspaceId,
  turns,
} from '@features/agent/stores/model';

const mockedStart = vi.mocked(startAgentTurn);
const loadSpy = vi.fn().mockResolvedValue(undefined);

function stubRuntime(): void {
  registerAgentRuntimeContext({
    workspaceId: () => 'w1',
    providerId: () => 'p1',
    modelId: () => 'm1',
    maxImages: () => 4,
    truncateHistory: () =>
      Promise.resolve({
        ok: true,
        replayText: 'replay',
        replayImages: [],
        destructiveCommitCompleted: true,
        warnings: [],
      }),
    loadSessionMessages: loadSpy,
    applyUsagePatch: () => undefined,
    refreshBudget: () => Promise.resolve(),
    touchSessionTime: () => undefined,
    generateTitle: () => undefined,
    reconcileTimes: () => undefined,
    askPending: () => false,
    clearAskPending: () => undefined,
    mergePersistedMessage: () => false,
  });
}

beforeEach(() => {
  setActivePinia(createPinia());
  turns.value = {};
  mockedStart.mockReset();
  loadSpy.mockClear();
  loadSpy.mockResolvedValue(undefined);
  mockedStart.mockResolvedValue({ ok: true, code: '', message: '', data: 't1' });
  stubRuntime();
  try {
    window.localStorage.removeItem('halo-need02-p1');
  } catch {
    /* ignore */
  }
  setActiveSessionId('s1');
  setActiveWorkspaceId('w1');
  void activeSessionId;
  void activeWorkspaceId;
});

afterEach(() => {
  try {
    window.localStorage.removeItem('halo-need02-p1');
  } catch {
    /* ignore */
  }
});

describe('发送成功后历史确认语义', () => {
  it('乐观开启时发送成功走静默确认且保留乐观气泡', async () => {
    const store = useAgentTurn();
    expect(await store.sendPrompt('hello')).toBe(true);
    expect(loadSpy).toHaveBeenCalledTimes(1);
    expect(loadSpy.mock.calls[0]?.[1]).toMatchObject({ background: true, preserveBudget: true });
    const pending = ensureTurn('s1').pendingUser;
    expect(pending).not.toBeNull();
    expect(pending?.status).toBe('sending');
    expect(String(pending?.content || '')).toBe('hello');
  });

  it('乐观关闭时发送成功仍全量重拉保证新消息可见', async () => {
    try {
      window.localStorage.setItem('halo-need02-p1', 'off');
    } catch {
      /* ignore */
    }
    const store = useAgentTurn();
    expect(await store.sendPrompt('hello')).toBe(true);
    expect(loadSpy).toHaveBeenCalledTimes(1);
    expect(loadSpy.mock.calls[0]?.[1]).toMatchObject({ preserveBudget: true });
    expect((loadSpy.mock.calls[0]?.[1] as Record<string, unknown>)?.['background']).toBeUndefined();
    expect(ensureTurn('s1').pendingUser).toBeNull();
  });

  it('后端忙时恢复旧轮状态且不触发确认拉取', async () => {
    const seeded = ensureTurn('s1');
    seeded.requestId = 'old-req';
    seeded.lastPrompt = 'old-text';
    mockedStart.mockResolvedValueOnce({ ok: false, code: 'TURN_IN_PROGRESS', message: 'busy', data: '' });
    const store = useAgentTurn();
    expect(await store.sendPrompt('hello new')).toBe(false);
    expect(loadSpy).not.toHaveBeenCalled();
    const after = ensureTurn('s1');
    expect(after.requestId).toBe('old-req');
    expect(after.lastPrompt).toBe('old-text');
  });
});
