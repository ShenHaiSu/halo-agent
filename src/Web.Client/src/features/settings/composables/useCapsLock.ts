import { computed, ref } from 'vue';

/** 大写锁定提示文案集中常量，不散落魔法字符串。 */
export const CAPS_LOCK_HINT_TEXT = '大写锁定已开启';

/** 键盘事件里只用到 getModifierState，收窄类型以便单测注入伪事件。 */
export type CapsLockKeyEvent = Pick<KeyboardEvent, 'getModifierState'>;

/**
 * 大写锁定采样：浏览器没有主动查询 API，只能在按键时被动读 getModifierState('CapsLock')。
 * 三态 unknown（未采样）→ on / off，提示只在 on 时渲染；
 * 失焦立即归零到 unknown，避免在别处切换过大写再回来产生虚假提示。
 */
export function useCapsLock() {
  const state = ref<'unknown' | 'on' | 'off'>('unknown');
  const capsLockOn = computed(() => state.value === 'on');

  function sample(event: CapsLockKeyEvent): void {
    state.value = event.getModifierState('CapsLock') === true ? 'on' : 'off';
  }

  function onKeydown(event: CapsLockKeyEvent): void {
    sample(event);
  }

  // 个别键盘布局 / 输入法下 keyup 的采样更可靠，作为兜底。
  function onKeyup(event: CapsLockKeyEvent): void {
    sample(event);
  }

  function onBlur(): void {
    state.value = 'unknown';
  }

  return { state, capsLockOn, onKeydown, onKeyup, onBlur };
}
