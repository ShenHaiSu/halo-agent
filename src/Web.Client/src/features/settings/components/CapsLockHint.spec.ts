import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import { defineComponent, h, nextTick } from 'vue';
import { NInput } from 'naive-ui';
import CapsLockHint from './CapsLockHint.vue';
import { CAPS_LOCK_HINT_TEXT, useCapsLock } from '../composables/useCapsLock';

// jsdom 的 KeyboardEvent 不实现 getModifierState，这里按「大写锁定开启」打桩，
// 只验证「按键采样 → 提示渲染 → 失焦关闭」这条链路是否接通。
Object.defineProperty(KeyboardEvent.prototype, 'getModifierState', {
  configurable: true,
  value: (key: string) => key === 'CapsLock',
});

const Host = defineComponent({
  setup() {
    const caps = useCapsLock();
    return () =>
      h('div', [
        h(NInput, {
          type: 'password',
          'data-testid': 'caps-probe-input',
          onKeydown: caps.onKeydown,
          onKeyup: caps.onKeyup,
          onBlur: caps.onBlur,
        }),
        h(CapsLockHint, { show: caps.capsLockOn.value }),
      ]);
  },
});

describe('CapsLockHint 提示槽位', () => {
  it('show=false 时不渲染提示节点，仅保留固定高度槽位', () => {
    const wrapper = mount(CapsLockHint, { props: { show: false } });
    expect(wrapper.find('[data-testid="caps-lock-hint"]').exists()).toBe(false);
    expect(wrapper.find('.caps-lock-hint-slot').exists()).toBe(true);
  });

  it('show=true 时渲染提示文案', () => {
    const wrapper = mount(CapsLockHint, { props: { show: true } });
    expect(wrapper.text()).toContain(CAPS_LOCK_HINT_TEXT);
  });

  it('密码框按键采样后提示出现，失焦即消失', async () => {
    const wrapper = mount(Host, { attachTo: document.body });
    const input = wrapper.find('[data-testid="caps-probe-input"] input').element;
    input.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true }));
    await nextTick();
    expect(wrapper.find('[data-testid="caps-lock-hint"]').exists()).toBe(true);
    input.dispatchEvent(new FocusEvent('blur'));
    await nextTick();
    expect(wrapper.find('[data-testid="caps-lock-hint"]').exists()).toBe(false);
    wrapper.unmount();
  });
});
