import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent } from 'vue';
import { mount } from '@vue/test-utils';

const { removalMock } = vi.hoisted(() => ({
  removalMock: {
    purgeWorkspaceDirect: vi.fn(),
    busy: { value: false },
    canRemoveWorkspace: { value: true },
  },
}));

vi.mock('@features/workspace/composables/useWorkspaceRemoval', async () => {
  const { ref } = await import('vue');
  removalMock.busy = ref(false);
  removalMock.canRemoveWorkspace = ref(true);
  return { useWorkspaceRemoval: () => removalMock };
});

import { useWorkspaceDirectPurge } from './useWorkspaceDirectPurge';

const firstId = 'ws_direct_first';
const secondId = 'ws_direct_second';

function mountPurge() {
  let purge!: ReturnType<typeof useWorkspaceDirectPurge>;
  const wrapper = mount(
    defineComponent({
      setup() {
        purge = useWorkspaceDirectPurge();
        return () => null;
      },
    })
  );
  return { purge, wrapper };
}

beforeEach(() => {
  vi.clearAllMocks();
  removalMock.busy.value = false;
  removalMock.canRemoveWorkspace.value = true;
  removalMock.purgeWorkspaceDirect.mockResolvedValue(true);
});

afterEach(() => {
  vi.useRealTimers();
});

describe('设置页工作区双击彻底删除状态机', () => {
  it('首次点击仅进入 armed 态，不触发彻底删除', async () => {
    const { purge } = mountPurge();

    expect(await purge.handleClick(firstId)).toBe(false);
    expect(purge.armedId.value).toBe(firstId);
    expect(removalMock.purgeWorkspaceDirect).not.toHaveBeenCalled();
  });

  it('3 秒内再次点击同一工作区执行彻底删除并清空 armed 态', async () => {
    const { purge } = mountPurge();

    await purge.handleClick(firstId);
    expect(await purge.handleClick(firstId)).toBe(true);

    expect(removalMock.purgeWorkspaceDirect).toHaveBeenCalledTimes(1);
    expect(removalMock.purgeWorkspaceDirect).toHaveBeenCalledWith(firstId);
    expect(purge.armedId.value).toBeNull();
  });

  it('超过 3 秒后 armed 态自动重置，下一次点击重新进入确认', async () => {
    vi.useFakeTimers();
    const { purge } = mountPurge();

    await purge.handleClick(firstId);
    expect(purge.armedId.value).toBe(firstId);

    vi.advanceTimersByTime(3000);
    expect(purge.armedId.value).toBeNull();

    expect(await purge.handleClick(firstId)).toBe(false);
    expect(purge.armedId.value).toBe(firstId);
    expect(removalMock.purgeWorkspaceDirect).not.toHaveBeenCalled();
  });

  it('切换目标后第一次点击只 arm 新目标，不会误删上一个工作区', async () => {
    const { purge } = mountPurge();

    await purge.handleClick(firstId);
    expect(await purge.handleClick(secondId)).toBe(false);
    expect(purge.armedId.value).toBe(secondId);
    expect(removalMock.purgeWorkspaceDirect).not.toHaveBeenCalled();

    expect(await purge.handleClick(secondId)).toBe(true);
    expect(removalMock.purgeWorkspaceDirect).toHaveBeenCalledWith(secondId);
  });

  it('busy 期间点击忽略，空目标不 arm，cancel 清除 armed 态', async () => {
    const { purge } = mountPurge();
    expect(purge.canRemove.value).toBe(true);

    await purge.handleClick(firstId);
    purge.cancel();
    expect(purge.armedId.value).toBeNull();

    expect(await purge.handleClick('   ')).toBe(false);
    expect(purge.armedId.value).toBeNull();

    await purge.handleClick(firstId);
    removalMock.busy.value = true;
    expect(purge.busy.value).toBe(true);
    expect(await purge.handleClick(firstId)).toBe(false);
    expect(removalMock.purgeWorkspaceDirect).not.toHaveBeenCalled();
  });

  it('组件卸载时清理 armed 定时器', async () => {
    vi.useFakeTimers();
    const { purge, wrapper } = mountPurge();

    await purge.handleClick(firstId);
    wrapper.unmount();
    expect(purge.armedId.value).toBeNull();
    expect(() => vi.advanceTimersByTime(3000)).not.toThrow();
  });
});
