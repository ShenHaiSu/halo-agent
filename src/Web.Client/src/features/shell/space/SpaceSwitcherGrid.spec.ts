import { afterEach, describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import SpaceSwitcherGrid from './SpaceSwitcherGrid.vue';
import { SPACE_MODES, type SpaceKind } from './spaceMode';

const ALL_KINDS: SpaceKind[] = ['workbench', 'roleplay', 'serverCtrl', 'multimedia'];

function mountGrid(current: SpaceKind) {
  return mount(SpaceSwitcherGrid, {
    props: { current },
    attachTo: document.body,
    global: { plugins: [naive] },
  });
}

afterEach(() => {
  document.body.innerHTML = '';
});

describe('模式切换按钮组', () => {
  it.each(ALL_KINDS)('current=%s 时恰好三个按钮且不含当前模式', (current) => {
    const wrapper = mountGrid(current);
    const btns = wrapper.findAll('[data-testid^="space-switch-"]');
    expect(btns).toHaveLength(3);
    const ids = btns.map((b) => b.attributes('data-testid'));
    expect(ids).not.toContain(`space-switch-${current}`);
    expect(ids).toEqual(SPACE_MODES.filter((m) => m.kind !== current).map((m) => `space-switch-${m.kind}`));
    wrapper.unmount();
  });

  it('末项（第三个）占满整行形成 2+1 布局', () => {
    const wrapper = mountGrid('workbench');
    const btns = wrapper.findAll('[data-testid^="space-switch-"]');
    expect(btns[0].classes()).not.toContain('col-span-2');
    expect(btns[1].classes()).not.toContain('col-span-2');
    expect(btns[2].classes()).toContain('col-span-2');
    wrapper.unmount();
  });

  it('点击按钮 emit switch 且携带目标 kind', async () => {
    const wrapper = mountGrid('workbench');
    await wrapper.get('[data-testid="space-switch-roleplay"]').trigger('click');
    expect(wrapper.emitted('switch')).toEqual([['roleplay']]);
    wrapper.unmount();
  });

  it('根容器采用两列栅格布局', () => {
    const wrapper = mountGrid('serverCtrl');
    const classes = wrapper.classes();
    expect(classes).toContain('grid');
    expect(classes).toContain('grid-cols-2');
    expect(classes).toContain('gap-1.5');
    wrapper.unmount();
  });
});
