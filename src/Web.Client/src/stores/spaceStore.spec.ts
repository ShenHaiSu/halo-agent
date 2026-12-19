import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useSpaceStore } from '@/stores/spaceStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { activeSessionId, activeWorkspaceId } from '@features/agent/stores/model';

const bridge = vi.hoisted(() => ({ listSpaceSessions: vi.fn() }));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => ({ listSpaceSessions: bridge.listSpaceSessions }) };
});

const rpRow = (id: string) => ({
  sessionId: id,
  title: id,
  setupComplete: false,
  cardLocked: false,
  activeCardId: null,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
});

const codingRow = rpRow('coding-session');

describe('spaceStore 模式壳会话隔离', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.clearAllMocks();
    bridge.listSpaceSessions.mockResolvedValue({
      ok: true,
      data: [rpRow('rp_alpha'), rpRow('rp_beta'), codingRow],
    });
    activeSessionId.value = 'coding-session';
    activeWorkspaceId.value = 'ws-coding';
  });

  it('四模式 switchSpace 正确更新 activeSpaceKind', () => {
    const s = useSpaceStore();
    expect(s.activeSpaceKind).toBe('workbench');
    for (const kind of ['roleplay', 'serverCtrl', 'multimedia', 'workbench'] as const) {
      s.switchSpace(kind);
      expect(s.activeSpaceKind).toBe(kind);
    }
  });

  it('roleplay 列表只含 rp_* 行，coding 数据不串入', async () => {
    const s = useSpaceStore();
    await s.loadSpaceSessions('roleplay');
    expect(bridge.listSpaceSessions).toHaveBeenCalledTimes(1);
    expect(s.sessionsByKind.roleplay.map((row) => row.sessionId)).toEqual(['rp_alpha', 'rp_beta']);
    expect(s.sessionsByKind.workbench).toEqual([]);
    expect(s.sessionsByKind.serverCtrl).toEqual([]);
    expect(s.sessionsByKind.multimedia).toEqual([]);
  });

  it('切回 workbench 后 coding 数据仍独立、roleplay 列表不被清空', async () => {
    const s = useSpaceStore();
    await s.loadSpaceSessions('roleplay');
    s.switchSpace('roleplay');
    s.switchSpace('workbench');
    expect(s.activeSpaceKind).toBe('workbench');
    expect(s.sessionsByKind.roleplay).toHaveLength(2);
    expect(s.sessionsByKind.workbench).toEqual([]);
  });

  it('lastSelectedByKind 各模式独立记忆不串台', () => {
    const s = useSpaceStore();
    s.selectSpaceSession('workbench', 'ws-1');
    s.selectSpaceSession('roleplay', 'rp-1');
    s.selectSpaceSession('serverCtrl', 'sc-1');
    s.selectSpaceSession('multimedia', 'mm-1');
    expect(s.lastSelectedByKind).toEqual({
      workbench: 'ws-1',
      roleplay: 'rp-1',
      serverCtrl: 'sc-1',
      multimedia: 'mm-1',
    });
    expect(s.activeSessionId).toBe('rp-1');
    s.selectSpaceSession('workbench', 'ws-2');
    expect(s.activeSessionId).toBe('rp-1');
    expect(s.lastSelectedByKind.roleplay).toBe('rp-1');
  });

  it('roleplay 切模式/选会话对 workspaceStore 与 model 转发 ref 零写入', () => {
    const s = useSpaceStore();
    const ws = useWorkspaceStore();
    ws.activeWorkspaceId = 'ws-coding';
    const wsSnap = ws.activeWorkspaceId;
    const modelSessionSnap = activeSessionId.value;
    const modelWorkspaceSnap = activeWorkspaceId.value;

    s.switchSpace('roleplay');
    s.selectSpaceSession('roleplay', 'rp_alpha');

    expect(ws.activeWorkspaceId).toBe(wsSnap);
    expect(activeSessionId.value).toBe(modelSessionSnap);
    expect(activeWorkspaceId.value).toBe(modelWorkspaceSnap);
    expect(s.activeSessionId).toBe('rp_alpha');
  });

  it('loadSpaceSessions 失败时 catch 非空且列表保持空', async () => {
    const s = useSpaceStore();
    bridge.listSpaceSessions.mockRejectedValueOnce(new Error('bridge down'));
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    await s.loadSpaceSessions('roleplay');
    expect(s.sessionsByKind.roleplay).toEqual([]);
    expect(warn).toHaveBeenCalled();
    warn.mockRestore();
  });
});
