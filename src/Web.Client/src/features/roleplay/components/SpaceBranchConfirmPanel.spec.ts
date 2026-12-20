import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import SpaceBranchConfirmPanel from './SpaceBranchConfirmPanel.vue';
import type { HistoryBranchContext, HistoryBranchSnapshot } from '@features/session/utils/historyAnchor';

const target: HistoryBranchContext = {
  sessionId: 'rp_source',
  anchorMessageId: 'msg-anchor',
  anchorText: '锚点提问全文',
  turnNumber: 3,
  setupComplete: true,
  snapshotAvailable: true,
};

const snapshot: HistoryBranchSnapshot = {
  turnNumber: 3,
  cardName: '林小姐',
  cardLocked: true,
  worldbookCount: 4,
  modelWriteCount: 2,
  eventCount: 5,
  frozenAtUtc: '2026-01-02T03:04:05Z',
};

function render(props: Record<string, unknown> = {}) {
  return mount(SpaceBranchConfirmPanel, {
    props: { visible: true, target, snapshot, ...props },
  });
}

describe('空间分支确认面板', () => {
  it('渲染回合标题、锚点摘要、快照清单与独立继续文案', () => {
    const wrapper = render();
    expect(wrapper.get('[data-testid="space-branch-title"]').text()).toBe('从第 3 回合分支');
    expect(wrapper.get('[data-testid="space-branch-anchor"]').text()).toContain('锚点提问全文');
    expect(wrapper.get('[data-testid="space-branch-card"]').text()).toContain('林小姐 · 已锁定');
    expect(wrapper.get('[data-testid="space-branch-worldbook"]').text()).toContain('世界书 4 条，含模型写入 2 条');
    expect(wrapper.get('[data-testid="space-branch-events"]').text()).toContain('事件 5 条');
    expect(wrapper.get('[data-testid="space-branch-frozen-at"]').text()).toContain('固化时点');
    expect(wrapper.get('[data-testid="space-branch-explainer"]').text()).toBe(
      '新会话将从第 3 回合结束时的世界状态继续；此后变化不串入，分支修改与原会话互不影响'
    );
    expect(wrapper.find('svg').exists()).toBe(true);
  });

  it('未配置和无快照分别禁用并显示既有错误码', async () => {
    const unconfigured = render({ target: { ...target, setupComplete: false } });
    expect(unconfigured.get('[data-testid="space-branch-confirm"]').attributes('disabled')).toBeDefined();
    expect(unconfigured.get('[data-testid="space-branch-error"]').text()).toContain('ROLEPLAY_BRANCH_UNCONFIGURED');
    await unconfigured.get('[data-testid="space-branch-confirm"]').trigger('click');
    expect(unconfigured.emitted('confirm')).toBeUndefined();

    const noSnapshot = render({ target: { ...target, snapshotAvailable: false } });
    expect(noSnapshot.get('[data-testid="space-branch-confirm"]').attributes('disabled')).toBeDefined();
    expect(noSnapshot.get('[data-testid="space-branch-error"]').text()).toContain('ROLEPLAY_BRANCH_NO_SNAPSHOT');
  });

  it('loading 与失败状态不伪造成功，并保留错误码', () => {
    const loading = render({ loading: true });
    expect(loading.find('[data-testid="space-branch-loading"]').exists()).toBe(true);
    expect(loading.get('[data-testid="space-branch-confirm"]').attributes('disabled')).toBeDefined();

    const failed = render({ errorCode: 'ROLEPLAY_BRANCH_NO_SNAPSHOT', error: '锚点回合没有可用快照' });
    expect(failed.get('[data-testid="space-branch-error"]').text()).toContain('ROLEPLAY_BRANCH_NO_SNAPSHOT');
    expect(failed.get('[data-testid="space-branch-error"]').text()).toContain('锚点回合没有可用快照');
  });

  it('确认和取消只通过事件通知容器', async () => {
    const wrapper = render();
    await wrapper.get('[data-testid="space-branch-confirm"]').trigger('click');
    await wrapper.get('[data-testid="space-branch-cancel"]').trigger('click');
    expect(wrapper.emitted('confirm')).toHaveLength(1);
    expect(wrapper.emitted('cancel')).toHaveLength(1);
  });
});
