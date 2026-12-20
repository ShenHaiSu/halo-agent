import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import type { TurnSummary } from '@shared/bridge/hostBridge';
import RoleplayTimelineSummarySection from './RoleplayTimelineSummarySection.vue';

const summary = {
  turnId: 'uturn-msg-1',
  turnSeq: 1,
  userPreview: '用户预览',
  finalPreview: '助手预览',
  status: 'ok',
} as unknown as TurnSummary;

describe('角色扮演时间线摘要', () => {
  it('用户和助手消息分别保留真实回合菜单锚点', async () => {
    const wrapper = mount(RoleplayTimelineSummarySection, { props: { summaries: [summary] } });
    await wrapper.get('[data-testid="roleplay-user-message"]').trigger('contextmenu');
    await wrapper.get('[data-testid="roleplay-assistant-message"]').trigger('contextmenu');
    expect(wrapper.emitted('user-menu')?.[0]?.[1]).toBe('uturn-msg-1');
    expect(wrapper.emitted('assistant-menu')?.[0]?.[1]).toBe('uturn-msg-1');
  });
});
