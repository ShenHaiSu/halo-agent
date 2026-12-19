/** 发送链角色扮演门禁单测：按空间类型分流、未就绪不读草稿、workbench 判据不变。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ref } from 'vue';

const stubs = vi.hoisted(() => ({
  workspace: { activeSessionId: '' as string, activeSession: null as null | { id: string }, isHistoryReadonly: false },
  space: { activeSpaceKind: 'workbench' as string, activeSessionId: '' as string },
  config: { config: null as unknown },
  turn: { sendPrompt: vi.fn(), bindTurn: vi.fn(), stopGenerating: vi.fn() },
  stream: { isGenerating: false, bindStream: vi.fn() },
  cards: { subAgents: undefined as unknown, bindCards: vi.fn() },
  telemetry: { bindTelemetry: vi.fn() },
  messageWarning: vi.fn(),
  dialogWarning: vi.fn(),
}));

vi.mock('naive-ui', async (importOriginal) => {
  const orig = await importOriginal<typeof import('naive-ui')>();
  return {
    ...orig,
    useMessage: () => ({ warning: stubs.messageWarning }),
    useDialog: () => ({ warning: stubs.dialogWarning }),
  };
});
vi.mock('@/stores/workspaceStore', () => ({ useWorkspaceStore: () => stubs.workspace }));
vi.mock('@/stores/subSessionStore', () => ({ useSubSessionStore: () => ({}) }));
vi.mock('@/stores/spaceStore', () => ({ useSpaceStore: () => stubs.space }));
vi.mock('@features/roleplay/stores/useSpaceConfigStore', () => ({ useSpaceConfigStore: () => stubs.config }));
vi.mock('@features/agent/stores/useAgentTurn', () => ({ useAgentTurn: () => stubs.turn }));
vi.mock('@features/agent/stores/useAgentStream', () => ({ useAgentStream: () => stubs.stream }));
vi.mock('@features/agent/stores/useAgentCards', () => ({ useAgentCards: () => stubs.cards }));
vi.mock('@features/agent/stores/useAgentTelemetry', () => ({ useAgentTelemetry: () => stubs.telemetry }));

import { haloEventBus } from '@shared/bridge/hostBridge';
import { useSendTurn } from './useSendTurn';
import type { ComposerApi } from './useComposer';

const emitSpy = vi.spyOn(haloEventBus, 'emitLocal');

// 本 composable 含 onMounted/onUnmounted，脱离组件调用会告警；仅抑制该预期告警，其余照常输出。
const origWarn = console.warn.bind(console);
vi.spyOn(console, 'warn').mockImplementation((...args: unknown[]) => {
  if (String(args[0] ?? '').includes('Lifecycle injection APIs')) return;
  origWarn(...(args as Parameters<typeof console.warn>));
});

function makeComposer(): ComposerApi {
  return { askMasked: ref(false), readEditorToDraft: vi.fn() } as unknown as ComposerApi;
}

beforeEach(() => {
  stubs.workspace.activeSessionId = 's1';
  stubs.workspace.activeSession = null;
  stubs.workspace.isHistoryReadonly = false;
  stubs.space.activeSpaceKind = 'workbench';
  stubs.space.activeSessionId = '';
  stubs.config.config = null;
  stubs.stream.isGenerating = false;
  stubs.turn.sendPrompt.mockReset();
  stubs.messageWarning.mockClear();
  emitSpy.mockClear();
});

describe('useSendTurn 角色扮演发送门禁', () => {
  it('workbench 沿用原判据：会话存在且非只读才可发送', () => {
    stubs.workspace.activeSessionId = 's1';
    expect(useSendTurn(makeComposer()).canSend.value).toBe(true);

    stubs.workspace.activeSessionId = '';
    stubs.workspace.activeSession = { id: 's2' };
    expect(useSendTurn(makeComposer()).canSend.value).toBe(true);

    stubs.workspace.isHistoryReadonly = true;
    expect(useSendTurn(makeComposer()).canSend.value).toBe(false);
  });

  it('roleplay 未就绪时 canSend 为 false', () => {
    stubs.space.activeSpaceKind = 'roleplay';
    stubs.space.activeSessionId = 'rp_1';
    stubs.config.config = null;
    expect(useSendTurn(makeComposer()).canSend.value).toBe(false);

    stubs.config.config = { setupComplete: true, cardParseable: false };
    expect(useSendTurn(makeComposer()).canSend.value).toBe(false);

    stubs.space.activeSessionId = '';
    stubs.config.config = { setupComplete: true, cardParseable: true };
    expect(useSendTurn(makeComposer()).canSend.value).toBe(false);
  });

  it('roleplay 未就绪发送：发事件并提示，不读草稿、不落发送', async () => {
    stubs.space.activeSpaceKind = 'roleplay';
    stubs.space.activeSessionId = 'rp_1';
    stubs.config.config = null;
    const readSpy = vi.fn();
    const c = { askMasked: ref(false), readEditorToDraft: readSpy } as unknown as ComposerApi;
    await useSendTurn(c).handleSend();
    expect(emitSpy).toHaveBeenCalledWith('roleplay:config-incomplete', { missing: ['card', 'worldbook', 'event'] });
    expect(stubs.messageWarning).toHaveBeenCalled();
    expect(readSpy).not.toHaveBeenCalled();
    expect(stubs.turn.sendPrompt).not.toHaveBeenCalled();
  });

  it('roleplay 就绪时 canSend 为 true', () => {
    stubs.space.activeSpaceKind = 'roleplay';
    stubs.space.activeSessionId = 'rp_1';
    stubs.config.config = { setupComplete: true, cardParseable: true };
    expect(useSendTurn(makeComposer()).canSend.value).toBe(true);
  });
});
