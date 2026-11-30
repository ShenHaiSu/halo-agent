import { describe, expect, it } from 'vitest';
import { useCapsLock, type CapsLockKeyEvent } from './useCapsLock';

function event(on: boolean): CapsLockKeyEvent {
  return { getModifierState: (key: string) => key === 'CapsLock' && on };
}

describe('useCapsLock 大写锁定采样', () => {
  it('首次按键采样到开启时显示提示', () => {
    const api = useCapsLock();
    expect(api.capsLockOn.value).toBe(false);
    api.onKeydown(event(true));
    expect(api.capsLockOn.value).toBe(true);
  });

  it('再次按键采样到关闭时隐藏提示', () => {
    const api = useCapsLock();
    api.onKeydown(event(true));
    api.onKeyup(event(false));
    expect(api.capsLockOn.value).toBe(false);
  });

  it('失焦立即归零，不残留旧状态', () => {
    const api = useCapsLock();
    api.onKeydown(event(true));
    api.onBlur();
    expect(api.state.value).toBe('unknown');
    expect(api.capsLockOn.value).toBe(false);
  });

  it('重新聚焦后等待下一次按键重新采样', () => {
    const api = useCapsLock();
    api.onKeydown(event(true));
    api.onBlur();
    api.onKeydown(event(false));
    expect(api.capsLockOn.value).toBe(false);
    api.onKeyup(event(true));
    expect(api.capsLockOn.value).toBe(true);
  });
});
