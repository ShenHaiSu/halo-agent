/** 发送链配置门禁兜底单测：后端 ROLEPLAY_CONFIG_REQUIRED 不落消息、不可重试、不重放。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

vi.mock('@shared/bridge/api/agent', () => ({ startAgentTurn: vi.fn() }));
vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const orig = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...orig, getBridgeTransport: () => ({}) as never };
});

import { startAgentTurn } from '@shared/bridge/api/agent';
import { haloEventBus } from '@shared/bridge/hostBridge';
import { useAgentTurn } from '@features/agent/stores/useAgentTurn';
import { registerAgentRuntimeContext } from '@features/agent/stores/runtime';
import { getPendingUser, getTurn, setActiveSessionId, setActiveWorkspaceId, turns } from '@features/agent/stores/model';

const mockedStart = vi.mocked(startAgentTurn);
const emitSpy = vi.spyOn(haloEventBus, 'emitLocal');
const loadSpy = vi.fn().mockResolvedValue(undefined);

function stubRuntime(): void {
  registerAgentRuntimeContext({
    workspaceId: () => 'w1',
    providerId: () => 'p1',
    modelId: () => 'm1',
    maxImages: () => 4,
    truncateHistory: () =>
      Promise.resolve({ ok: true, replayText: 'replay', replayImages: [], destructiveCommitCompleted: true, warnings: [] }),
    loadSessionMessages: loadSpy,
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
  emitSpy.mockClear();
  stubRuntime();
  setActiveSessionId('s1');
  setActiveWorkspaceId('w1');
});

describe('useAgentTurn 配置门禁兜底', () => {
  it('配置不齐：不可重试、发事件、pending 不留、不重放不落消息', async () => {
    mockedStart.mockResolvedValue({ ok: false, code: 'ROLEPLAY_CONFIG_REQUIRED', message: '配置未完成' });
    const store = useAgentTurn();
    expect(await store.sendPrompt('hello')).toBe(false);
    expect(mockedStart).toHaveBeenCalledTimes(1);
    const t = getTurn('s1');
    expect(t?.lastErrorInfo).toMatchObject({ code: 'ROLEPLAY_CONFIG_REQUIRED', retry: false });
    expect(t?.isGenerating).toBe(false);
    expect(t?.streamingActive).toBe(false);
    expect(t?.requestId).toBe('');
    expect(getPendingUser('s1')).toBeNull();
    expect(emitSpy).toHaveBeenCalledWith('roleplay:config-incomplete', {});
    expect(loadSpy).not.toHaveBeenCalled();
  });

  it('其它启动失败仍走通用兜底：可重试标记保持原语义', async () => {
    mockedStart.mockResolvedValue({ ok: false, code: 'AGENT_START_ERROR', message: 'boom' });
    const store = useAgentTurn();
    expect(await store.sendPrompt('hello')).toBe(false);
    expect(getTurn('s1')?.lastErrorInfo).toMatchObject({ code: 'AGENT_START_ERROR', retry: true });
    expect(emitSpy).not.toHaveBeenCalledWith('roleplay:config-incomplete', {});
  });
});
