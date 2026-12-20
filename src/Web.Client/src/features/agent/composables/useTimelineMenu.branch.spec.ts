import { beforeEach, describe, expect, it, vi } from 'vitest';
import { setHistoryCapabilitiesState } from '@shared/bridge/hostBridge';
import type { HistoryBranchContext, HistoryBranchSnapshot } from '@features/session/utils/historyAnchor';

const mocks = vi.hoisted(() => ({
  bridge: { branchSpaceSession: vi.fn(), getSpaceConfig: vi.fn() },
  workspace: { activeSessionId: 'coding-session', branchFromMessage: vi.fn() },
  space: {
    activeSessionId: 'rp_source',
    rememberBranchResult: vi.fn(),
    switchSpace: vi.fn(),
    selectSpaceSession: vi.fn(),
    loadSpaceSessions: vi.fn(),
    getBranchProvenance: vi.fn(() => null),
  },
  message: { success: vi.fn(), error: vi.fn(), warning: vi.fn() },
  dialog: { warning: vi.fn() },
  stream: { generating: null as unknown, streaming: null as unknown },
  turn: { isCompacting: vi.fn(() => false) },
}));

vi.mock('naive-ui', () => ({ useDialog: () => mocks.dialog, useMessage: () => mocks.message }));
vi.mock('@/stores/workspaceStore', () => ({ useWorkspaceStore: () => mocks.workspace }));
vi.mock('@/stores/spaceStore', () => ({ useSpaceStore: () => mocks.space }));
vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...actual, getHostBridge: () => mocks.bridge };
});
vi.mock('@features/agent/stores/useAgentStream', async () => {
  const { ref } = await import('vue');
  mocks.stream.generating = ref(false);
  mocks.stream.streaming = ref(false);
  return {
    useAgentStream: () => ({
      get isGenerating() {
        return (mocks.stream.generating as { value: boolean }).value;
      },
      get streamingActive() {
        return (mocks.stream.streaming as { value: boolean }).value;
      },
    }),
  };
});
vi.mock('@features/agent/stores/useAgentTurn', () => ({ useAgentTurn: () => mocks.turn }));

import { roleplayTimelineSource } from './timelineDataSource';
import { useTimelineMenu } from './useTimelineMenu';

const snapshot: HistoryBranchSnapshot = {
  turnNumber: 4,
  cardName: '林小姐',
  cardLocked: true,
  worldbookCount: 3,
  modelWriteCount: 1,
  eventCount: 2,
  frozenAtUtc: '2026-01-02T00:00:00Z',
};

const context: HistoryBranchContext = {
  sessionId: 'rp_source',
  anchorMessageId: 'msg-4',
  anchorText: '锚点消息',
  turnNumber: 4,
  title: '原故事',
  setupComplete: true,
  snapshot,
  snapshotAvailable: true,
};

const branchResult = {
  sessionId: 'rp_branch',
  sourceSessionId: 'rp_source',
  anchorSnapshotId: 'snap-4',
  anchorTurnId: 'turn-4',
  snapshotCount: 4,
  cardDisplayName: '林小姐',
  worldbookCount: 3,
  eventCount: 2,
  frozenAtUtc: '2026-01-02T00:00:00Z',
};

function source(preview?: () => Promise<{ snapshotAvailable?: boolean; snapshot?: HistoryBranchSnapshot | null }>) {
  return roleplayTimelineSource({
    summaries: [],
    getSessionId: () => 'rp_source',
    getBranchPreview: preview || (async () => ({ snapshotAvailable: true, snapshot })),
  });
}

async function openBranchMenu(menu: ReturnType<typeof useTimelineMenu>, branch = context) {
  menu.openMenu({ clientX: 20, clientY: 30 } as MouseEvent, {
    kind: 'user',
    id: branch.anchorMessageId,
    text: branch.anchorText,
    canBranch: true,
    branch,
  });
  await menu.onMenuBranch();
}

beforeEach(() => {
  vi.clearAllMocks();
  (mocks.stream.generating as { value: boolean }).value = false;
  (mocks.stream.streaming as { value: boolean }).value = false;
  mocks.turn.isCompacting.mockReturnValue(false);
  mocks.workspace.branchFromMessage.mockResolvedValue({ ok: true });
  mocks.space.loadSpaceSessions.mockResolvedValue(undefined);
  mocks.bridge.branchSpaceSession.mockResolvedValue({ ok: true, data: branchResult });
  mocks.bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: { setupComplete: true, cardMetadata: null } });
  setHistoryCapabilitiesState({
    historyAnchors: true,
    replayImages: true,
    atomicHistoryMutex: true,
    strictBranchRollback: true,
    turnDelete: true,
  });
});

describe('独立空间分支菜单链路', () => {
  it('右键打开确认面板，确认后调用冻结桥并切换独立角色扮演会话', async () => {
    const menu = useTimelineMenu(source());
    await openBranchMenu(menu);
    expect(menu.branchPanel.visible).toBe(true);
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();

    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).toHaveBeenCalledWith({ sessionId: 'rp_source', anchorMessageId: 'msg-4', title: '原故事' });
    expect(mocks.space.rememberBranchResult).toHaveBeenCalled();
    expect(mocks.space.switchSpace).toHaveBeenCalledWith('roleplay');
    expect(mocks.space.selectSpaceSession).toHaveBeenCalledWith('roleplay', 'rp_branch');
    expect(mocks.workspace.branchFromMessage).not.toHaveBeenCalled();
  });

  it('桥调用期间暴露 loading，完成后才切换', async () => {
    let complete: (value: { ok: boolean; data: typeof branchResult }) => void = () => undefined;
    mocks.bridge.branchSpaceSession.mockImplementation(
      () =>
        new Promise((resolve) => {
          complete = resolve;
        })
    );
    const menu = useTimelineMenu(source());
    await openBranchMenu(menu);
    const pending = menu.onBranchConfirm();
    expect(menu.branchPanel.loading).toBe(true);
    expect(mocks.space.selectSpaceSession).not.toHaveBeenCalled();
    complete({ ok: true, data: branchResult });
    await pending;
    expect(menu.branchPanel.loading).toBe(false);
    expect(mocks.space.selectSpaceSession).toHaveBeenCalledWith('roleplay', 'rp_branch');
  });

  it('桥失败保留错误且不执行 coding 或角色扮演切换', async () => {
    mocks.bridge.branchSpaceSession.mockResolvedValue({
      ok: false,
      code: 'ROLEPLAY_BRANCH_NO_SNAPSHOT',
      message: '锚点回合没有可用快照',
    });
    const menu = useTimelineMenu(source());
    await openBranchMenu(menu);
    await menu.onBranchConfirm();
    expect(menu.branchPanel.errorCode).toBe('ROLEPLAY_BRANCH_NO_SNAPSHOT');
    expect(mocks.message.error).toHaveBeenCalledWith('锚点回合没有可用快照');
    expect(mocks.space.selectSpaceSession).not.toHaveBeenCalled();
    expect(mocks.workspace.branchFromMessage).not.toHaveBeenCalled();
  });

  it('默认配置预览也会在未配置时 fail-closed', async () => {
    mocks.bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: { setupComplete: false, cardMetadata: null } });
    const menu = useTimelineMenu(roleplayTimelineSource({ getSessionId: () => 'rp_source' }));
    await openBranchMenu(menu);
    expect(menu.branchPanel.errorCode).toBe('ROLEPLAY_BRANCH_UNCONFIGURED');
    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();
  });

  it('无快照预览直接禁用确认，不调用桥', async () => {
    const menu = useTimelineMenu(source(async () => ({ snapshotAvailable: false })));
    await openBranchMenu(menu);
    expect(menu.branchPanel.errorCode).toBe('ROLEPLAY_BRANCH_NO_SNAPSHOT');
    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();
  });

  it('未配置预览使用既有错误码', async () => {
    const menu = useTimelineMenu(source());
    await openBranchMenu(menu, { ...context, setupComplete: false });
    expect(menu.branchPanel.errorCode).toBe('ROLEPLAY_BRANCH_UNCONFIGURED');
    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();
  });

  it('桥已创建后切换失败只提示，不误报为可重试的分支失败', async () => {
    const dataSource = source();
    dataSource.onBranchSuccess = vi.fn().mockRejectedValue(new Error('switch down'));
    const menu = useTimelineMenu(dataSource);
    await openBranchMenu(menu);
    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).toHaveBeenCalledTimes(1);
    expect(mocks.message.warning).toHaveBeenCalledWith(expect.stringContaining('分支已创建，但切换失败'));
    expect(mocks.message.error).not.toHaveBeenCalled();
  });

  it('没有预览能力且没有快照时 fail-closed', async () => {
    const dataSource = roleplayTimelineSource({ getSessionId: () => 'rp_source' });
    dataSource.getBranchPreview = undefined;
    const menu = useTimelineMenu(dataSource);
    await openBranchMenu(menu, { ...context, snapshot: null, snapshotAvailable: undefined });
    expect(menu.branchPanel.errorCode).toBe('ROLEPLAY_BRANCH_UNCONFIGURED');
    await menu.onBranchConfirm();
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();
  });

  it('roleplay 不暴露 coding 整轮删除入口', () => {
    const menu = useTimelineMenu(roleplayTimelineSource());
    menu.openMenu({ clientX: 20, clientY: 30 } as MouseEvent, {
      kind: 'user',
      id: 'msg-roleplay',
      text: 'roleplay',
      canBranch: true,
    });
    expect(menu.menuCanDelete.value).toBe(false);
  });

  it('coding 生成态不锁 roleplay 分支菜单', async () => {
    (mocks.stream.generating as { value: boolean }).value = true;
    const menu = useTimelineMenu(roleplayTimelineSource());
    await openBranchMenu(menu);
    expect(menu.menuBusy.value).toBe(false);
    expect(menu.branchPanel.visible).toBe(true);
  });

  it('coding 菜单仍走原分支路径，不串入空间桥', async () => {
    const menu = useTimelineMenu();
    menu.openMenu({ clientX: 20, clientY: 30 } as MouseEvent, {
      kind: 'user',
      id: 'msg-coding',
      text: 'coding',
      canBranch: true,
    });
    await menu.onMenuBranch();
    expect(mocks.workspace.branchFromMessage).toHaveBeenCalledWith('msg-coding', 'user', undefined);
    expect(mocks.bridge.branchSpaceSession).not.toHaveBeenCalled();
  });
});
