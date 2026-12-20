import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import SpaceBranchAnchorBar from './SpaceBranchAnchorBar.vue';
import type { HistoryBranchProvenance } from '@features/session/utils/historyAnchor';

const provenance: HistoryBranchProvenance = {
  sourceSessionId: 'rp_source',
  sourceSessionTitle: '原故事',
  sourceDeleted: false,
  anchorTurnNumber: 4,
  branchDepth: 2,
};

describe('空间分支锚点条', () => {
  it('展示来源、回合和叠加分支 marker，并可返回原会话', async () => {
    const wrapper = mount(SpaceBranchAnchorBar, { props: { provenance } });
    expect(wrapper.get('[data-testid="space-branch-anchor-text"]').text()).toContain('分支自《原故事》');
    expect(wrapper.get('[data-testid="space-branch-anchor-text"]').text()).toContain('第 4 回合');
    expect(wrapper.get('[data-testid="space-branch-marker"]').text()).toBe(':branch::branch:');
    await wrapper.get('[data-testid="space-branch-return"]').trigger('click');
    expect(wrapper.emitted('return')).toHaveLength(1);
  });

  it('源已删时保留持久化文案并禁用返回，分支仍可展示', () => {
    const wrapper = mount(SpaceBranchAnchorBar, {
      props: { provenance: { ...provenance, sourceSessionId: null, sourceSessionTitle: null, sourceDeleted: true } },
    });
    expect(wrapper.get('[data-testid="space-branch-anchor-text"]').text()).toContain('源已删');
    expect(wrapper.get('[data-testid="space-branch-return"]').attributes('disabled')).toBeDefined();
    expect(wrapper.get('[data-testid="space-branch-marker"]').text()).toContain(':branch:');
  });

  it('非分支会话不渲染锚点条', () => {
    const wrapper = mount(SpaceBranchAnchorBar, { props: { provenance: null } });
    expect(wrapper.find('[data-testid="space-branch-anchor-bar"]').exists()).toBe(false);
  });
});
