import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import { createPinia, getActivePinia, setActivePinia } from 'pinia';
import { computed, defineComponent, inject } from 'vue';

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const orig = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...orig, getHostBridge: () => ({}) as never, getBridgeTransport: () => ({}) as never };
});

vi.mock('naive-ui', async (importOriginal) => {
  const orig = await importOriginal<typeof import('naive-ui')>();
  return {
    ...orig,
    useDialog: () => ({ warning: vi.fn(), destroyAll: vi.fn() }),
    useMessage: () => ({ success: vi.fn(), error: vi.fn(), warning: vi.fn(), info: vi.fn() }),
  };
});

import { setHistoryCapabilitiesState, type TurnSummary } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import MessageTimeline from './MessageTimeline.vue';
import { TimelineViewKey, type TimelineViewModel } from '../composables/timelineViewKey';
import { roleplayTimelineSource, useSpaceTimelineSource, type TimelineDataSource } from '../composables/timelineDataSource';
import { useTimelineRowActions } from '../composables/useTimelineRowActions';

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

/** 替换 TimelineView，只读取装配层 provide 的场景，验证数据源确实驱动渲染。 */
const SceneProbe = defineComponent({
  name: 'SceneProbe',
  setup() {
    const scene = inject(TimelineViewKey, null) as TimelineViewModel | null;
    const count = computed(() => scene?.summaryList?.length ?? -1);
    const rendered = computed(() => {
      const first = scene?.summaryList?.[0];
      return scene && first ? scene.renderHtml(String(first.finalPreview || '')) : '';
    });
    return { count, rendered };
  },
  template: '<div><span data-testid="summary-count">{{ count }}</span><span data-testid="summary-rendered">{{ rendered }}</span></div>',
});

function renderWithSource(source: TimelineDataSource) {
  const pinia = getActivePinia();
  return mount(MessageTimeline, {
    props: { dataSource: source },
    global: { plugins: pinia ? [naive, pinia] : [naive], stubs: { TimelineView: SceneProbe } },
  });
}

beforeEach(() => {
  setActivePinia(createPinia());
});

describe('同一时间线注入不同渲染数据源', () => {
  it('工作区源渲染工作区摘要与正文', () => {
    const workspace = useWorkspaceStore();
    workspace.timelineSummaries = [makeSummary('turn-workspace')];
    const wrapper = renderWithSource(useSpaceTimelineSource());

    expect(wrapper.find('[data-testid="summary-count"]').text()).toBe('1');
    expect(wrapper.find('[data-testid="summary-rendered"]').text()).toContain('turn-workspace 正文');
    wrapper.unmount();
  });

  it('角色扮演源渲染注入摘要，且渲染前后工作区身份不变', () => {
    const workspace = useWorkspaceStore();
    workspace.activeWorkspaceId = 'workspace-keep';
    workspace.activeSessionId = 'session-keep';
    const codingReadSpy = vi.spyOn(workspace, 'getBlockContents');
    const source = roleplayTimelineSource({
      summaries: [makeSummary('turn-roleplay')],
      getBlockContents: vi.fn().mockResolvedValue({ items: {}, missing: [] }),
    });

    const wrapper = renderWithSource(source);

    expect(wrapper.find('[data-testid="summary-count"]').text()).toBe('1');
    expect(wrapper.find('[data-testid="summary-rendered"]').text()).toContain('turn-roleplay 正文');
    expect(workspace.activeWorkspaceId).toBe('workspace-keep');
    expect(workspace.activeSessionId).toBe('session-keep');
    expect(codingReadSpy).not.toHaveBeenCalled();
    wrapper.unmount();
  });

  it('行操作：角色扮演源禁用历史动作，不依赖编码库历史能力', () => {
    setHistoryCapabilitiesState({
      historyAnchors: false,
      replayImages: false,
      atomicHistoryMutex: false,
      strictBranchRollback: false,
      turnDelete: false,
    });
    const menu = { openTurnMenu: vi.fn(), openMenu: vi.fn() };
    const row = useTimelineRowActions({
      menu: menu as never,
      retryTurn: () => undefined,
      findSummary: () => makeSummary('turn-roleplay'),
      allowHistory: false,
    });

    row.onUserMenu({} as MouseEvent, { key: 'turn-roleplay' } as never);

    const target = menu.openTurnMenu.mock.calls[0]?.[1] as {
      canReplay: boolean;
      canBranch: boolean;
      actionDisabledReason: string;
    };
    expect(target.canReplay).toBe(false);
    expect(target.canBranch).toBe(false);
    expect(target.actionDisabledReason).toContain('当前会话不支持');
  });
});
