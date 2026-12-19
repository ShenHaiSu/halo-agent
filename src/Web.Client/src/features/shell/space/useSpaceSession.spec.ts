import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useSpaceStore } from '@/stores/spaceStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { activeSessionId, activeWorkspaceId } from '@features/agent/stores/model';
import { createSpaceSession, useSpaceSession } from '@features/shell/space/useSpaceSession';

const bridge = vi.hoisted(() => ({ getSpaceConfig: vi.fn() }));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => ({ getSpaceConfig: bridge.getSpaceConfig }) };
});

const configOf = (id: string) => ({
  sessionId: id,
  setupComplete: true,
  cardLocked: false,
  activeCardId: `card_${id}`,
  cardMetadata: null,
  worldbookOrder: [`wb_${id}`],
  stateJson: `{"who":"${id}"}`,
  providerId: 'p1',
  modelId: 'm1',
  updatedAtUtc: '2026-01-01T00:00:00Z',
});

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('useSpaceSession 会话视图与配置重载', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.resetAllMocks();
    activeSessionId.value = 'coding-session';
    activeWorkspaceId.value = 'ws-coding';
  });

  it('createSpaceSession 产出视图对象且派生独立草稿，不写 workspace store', () => {
    const ws = useWorkspaceStore();
    const wsSnap = ws.activeWorkspaceId;
    const modelSessionSnap = activeSessionId.value;
    const modelWorkspaceSnap = activeWorkspaceId.value;

    const session = createSpaceSession('roleplay', 'rp_a', configOf('rp_a'));
    expect(session.kind).toBe('roleplay');
    expect(session.id).toBe('rp_a');
    expect(session.config?.activeCardId).toBe('card_rp_a');
    expect(session.draft).toEqual({
      activeCardId: 'card_rp_a',
      worldbookOrder: ['wb_rp_a'],
      setupComplete: true,
      stateJson: '{"who":"rp_a"}',
    });
    expect(ws.activeWorkspaceId).toBe(wsSnap);
    expect(activeSessionId.value).toBe(modelSessionSnap);
    expect(activeWorkspaceId.value).toBe(modelWorkspaceSnap);
  });

  it('切换 activeSessionId 后触发 getSpaceConfig 重载且旧草稿先被清空', async () => {
    bridge.getSpaceConfig.mockImplementation(async (id: string) => ({ ok: true, data: configOf(id) }));
    const space = useSpaceStore();
    const { session, reload } = useSpaceSession();

    space.activeSessionId = 'rp_a';
    await reload();
    await flush();
    expect(bridge.getSpaceConfig).toHaveBeenCalledWith('rp_a');
    expect(session.value?.id).toBe('rp_a');
    expect(session.value?.draft?.activeCardId).toBe('card_rp_a');

    if (session.value?.draft) session.value.draft.stateJson = 'dirty-from-a';
    space.activeSessionId = 'rp_b';
    expect(session.value?.draft).toBeNull();
    await flush();
    expect(bridge.getSpaceConfig).toHaveBeenCalledWith('rp_b');
    expect(session.value?.id).toBe('rp_b');
    expect(session.value?.draft?.stateJson).toBe('{"who":"rp_b"}');
    expect(session.value?.draft?.activeCardId).toBe('card_rp_b');
  });

  it('getSpaceConfig 失败时草稿清空且会话 id 仍更新，不残留旧配置', async () => {
    bridge.getSpaceConfig.mockRejectedValue(new Error('bridge down'));
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const space = useSpaceStore();
    const { session } = useSpaceSession();

    space.activeSessionId = 'rp_a';
    await flush();
    expect(warn).toHaveBeenCalled();
    expect(session.value?.id).toBe('rp_a');
    expect(session.value?.config).toBeNull();
    expect(session.value?.draft).toBeNull();
    warn.mockRestore();
  });
});
