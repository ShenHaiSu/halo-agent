import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useSpaceStore } from '@/stores/spaceStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { activeSessionId, activeWorkspaceId } from '@features/agent/stores/model';
import type { HistoryBranchContext, HistoryBranchProvenance } from '@features/session/utils/historyAnchor';

const bridge = vi.hoisted(() => ({ listSpaceSessions: vi.fn() }));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => bridge };
});

const row = (id: string) => ({
  sessionId: id,
  title: id,
  setupComplete: true,
  cardLocked: false,
  activeCardId: 'card-1',
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
});

const result = (id: string) => ({
  sessionId: id,
  sourceSessionId: 'rp_source',
  anchorSnapshotId: 'snap-anchor',
  anchorTurnId: 'turn-4',
  snapshotCount: 4,
  cardDisplayName: '林小姐',
  worldbookCount: 3,
  eventCount: 2,
  frozenAtUtc: '2026-01-02T00:00:00Z',
});

const source: HistoryBranchContext = {
  sessionId: 'rp_source',
  anchorMessageId: 'msg-4',
  anchorText: '锚点',
  turnNumber: 4,
  title: '原故事',
  setupComplete: true,
  provenance: {
    sourceSessionId: 'rp_source',
    sourceSessionTitle: '原故事',
    sourceDeleted: false,
    branchDepth: 1,
  },
};

beforeEach(() => {
  localStorage.clear();
  setActivePinia(createPinia());
  vi.clearAllMocks();
  bridge.listSpaceSessions.mockResolvedValue({ ok: true, data: [] });
  activeSessionId.value = 'coding-session';
  activeWorkspaceId.value = 'ws-coding';
});

describe('空间分支 provenance 与身份隔离', () => {
  it('记录独立分支来源并叠加 marker，不写 coding 身份', () => {
    const workspace = useWorkspaceStore();
    workspace.activeWorkspaceId = 'ws-coding';
    workspace.activeSessionId = 'coding-session';
    const store = useSpaceStore();
    store.rememberBranchResult(result('rp_branch'), source);

    expect(store.getBranchProvenance('rp_branch')).toMatchObject({
      sourceSessionId: 'rp_source',
      sourceSessionTitle: '原故事',
      anchorTurnNumber: 4,
      branchDepth: 2,
      sourceDeleted: false,
    });
    expect(workspace.activeWorkspaceId).toBe('ws-coding');
    expect(workspace.activeSessionId).toBe('coding-session');
    expect(activeWorkspaceId.value).toBe('ws-coding');
    expect(activeSessionId.value).toBe('coding-session');
  });

  it('分支的分支深度继续叠加', () => {
    const store = useSpaceStore();
    store.rememberBranchResult(result('rp_branch'), source);
    const first = store.getBranchProvenance('rp_branch') as HistoryBranchProvenance;
    store.rememberBranchResult(
      { ...result('rp_branch_two'), sourceSessionId: 'rp_branch' },
      { ...source, sessionId: 'rp_branch', title: '原故事 :branch:', provenance: first }
    );
    expect(store.getBranchProvenance('rp_branch_two')?.branchDepth).toBe(3);
  });

  it('列表中的空 provenance 表示源已删并可持久化展示', async () => {
    bridge.listSpaceSessions.mockResolvedValue({
      ok: true,
      data: [{ ...row('rp_branch'), branchAnchorSnapshotId: 'snap-anchor', branchSourceJson: null }],
    });
    const store = useSpaceStore();
    await store.loadSpaceSessions('roleplay');
    expect(store.getBranchProvenance('rp_branch')).toMatchObject({ sourceDeleted: true, sourceSessionId: null });

    setActivePinia(createPinia());
    expect(useSpaceStore().getBranchProvenance('rp_branch')?.sourceDeleted).toBe(true);
  });
  it('只有标题 marker 时不误判为源已删', async () => {
    bridge.listSpaceSessions.mockResolvedValue({
      ok: true,
      data: [{ ...row('rp_branch'), title: '原故事:branch:rp_branch' }],
    });
    const store = useSpaceStore();
    await store.loadSpaceSessions('roleplay');
    expect(store.getBranchProvenance('rp_branch')?.sourceDeleted).toBe(false);
  });
});
