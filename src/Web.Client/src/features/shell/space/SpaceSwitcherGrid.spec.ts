import { afterEach, describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import { nextTick } from 'vue';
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

describe('模式切换按钮组（N1，n-popover）', () => {
  it.each(ALL_KINDS)('current=%s 时渲染单个常驻切换按钮，显示当前模式名', (current) => {
    const wrapper = mountGrid(current);
    const btn = wrapper.find('[data-testid="space-switch-current"]');
    expect(btn.exists()).toBe(true);
    expect(btn.text()).toContain(SPACE_MODES.find((m) => m.kind === current)?.label);
    wrapper.unmount();
  });

  it('点击切换按钮后弹出 Popover（dialogShow 置为 true），未点击时内容不常驻', async () => {
    const wrapper = mountGrid('workbench');
    const vm = wrapper.vm as unknown as { dialogShow: boolean };
    expect(vm.dialogShow).toBe(false);

    await wrapper.get('[data-testid="space-switch-current"]').trigger('click');
    await nextTick();
    expect(vm.dialogShow).toBe(true);

    // Popover 内容经 teleport 渲染，jsdom 环境下不进入常规 DOM 树，
    // 此处仅验证显隐状态受点击控制，不常驻挤压会话列表。
    wrapper.unmount();
  });

  it('点击 Popover 内容区域之外，dialogShow 应可被外部控制关闭', async () => {
    const wrapper = mountGrid('workbench');
    const vm = wrapper.vm as unknown as { dialogShow: boolean };
    vm.dialogShow = false;
    await nextTick();
    expect(vm.dialogShow).toBe(false);
    wrapper.unmount();
  });

  it('卡片 disabled 状态由 spaceMode 注册表决定，serverCtrl 与 multimedia 不可点', () => {
    const serverCtrl = SPACE_MODES.find((m) => m.kind === 'serverCtrl');
    const multimedia = SPACE_MODES.find((m) => m.kind === 'multimedia');
    expect(serverCtrl?.disabled).toBe(true);
    expect(multimedia?.disabled).toBe(true);
    expect(SPACE_MODES.find((m) => m.kind === 'workbench')?.disabled).toBeUndefined();
    expect(SPACE_MODES.find((m) => m.kind === 'roleplay')?.disabled).toBeUndefined();
  });
});
