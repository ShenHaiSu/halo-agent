/** 模式壳单测：roleplay 模式隐藏预算水位仪但保留全局模型选择器；切回工作区恢复水位仪。 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { mount } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import naive from 'naive-ui';

// naive-ui 的 useMessage 需要 Provider 祖先；单测里替换为无副作用 stub
vi.mock('naive-ui', async (importOriginal) => {
  const actual = await importOriginal<typeof import('naive-ui')>();
  return {
    ...actual,
    useMessage: () => ({ success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }),
  };
});

import WorkbenchTopBar from '@features/shell/components/WorkbenchTopBar.vue';
import { useSpaceStore } from '@/stores/spaceStore';

describe('模式壳顶栏', () => {
  let pinia: Pinia;

  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
  });

  afterEach(() => {
    document.body.innerHTML = '';
  });

  function mountTopBar() {
    return mount(WorkbenchTopBar, {
      attachTo: document.body,
      global: { plugins: [pinia, naive] },
    });
  }

  it('工作区模式渲染预算水位仪与模型选择器', () => {
    const spaceStore = useSpaceStore();
    spaceStore.switchSpace('workbench');
    const wrapper = mountTopBar();
    expect(wrapper.find('[data-testid="context-quota-meter-badge"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="topbar-model-select"]').exists()).toBe(true);
    wrapper.unmount();
  });

  it('角色扮演模式隐藏预算水位仪但保留模型选择器', async () => {
    const spaceStore = useSpaceStore();
    spaceStore.switchSpace('roleplay');
    const wrapper = mountTopBar();
    await wrapper.vm.$nextTick();
    expect(wrapper.find('[data-testid="context-quota-meter-badge"]').exists()).toBe(false);
    expect(wrapper.find('[data-testid="topbar-model-select"]').exists()).toBe(true);
    wrapper.unmount();
  });

  it('切回工作区模式恢复预算水位仪', async () => {
    const spaceStore = useSpaceStore();
    spaceStore.switchSpace('roleplay');
    const wrapper = mountTopBar();
    await wrapper.vm.$nextTick();
    expect(wrapper.find('[data-testid="context-quota-meter-badge"]').exists()).toBe(false);
    spaceStore.switchSpace('workbench');
    await wrapper.vm.$nextTick();
    expect(wrapper.find('[data-testid="context-quota-meter-badge"]').exists()).toBe(true);
    wrapper.unmount();
  });
});
