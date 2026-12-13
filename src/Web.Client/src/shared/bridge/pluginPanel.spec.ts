// @vitest-environment node
/** 插件面板路径校验与 URL 解析（纯函数）。 */
import { describe, expect, it } from 'vitest';
import { findPanelEntry, isSafePluginEntry, resolvePluginPanelUrl } from './pluginPanel';

describe('插件 UI entry 安全校验', () => {
  it('接受相对路径与合法扩展名', () => {
    expect(isSafePluginEntry('ui/panel.js')).toBe(true);
    expect(isSafePluginEntry('panel.vue')).toBe(true);
  });

  it('拒绝 ../、绝对路径、盘符与危险扩展名', () => {
    expect(isSafePluginEntry('../secret.js')).toBe(false);
    expect(isSafePluginEntry('ui/../../x.js')).toBe(false);
    expect(isSafePluginEntry('/abs/panel.js')).toBe(false);
    expect(isSafePluginEntry('C:\\abs\\panel.js')).toBe(false);
    expect(isSafePluginEntry('ui/panel.exe')).toBe(false);
    expect(isSafePluginEntry('')).toBe(false);
  });

  it('findPanelEntry 只取 plugin-panel 且安全的 entry', () => {
    const entry = findPanelEntry([
      { slot: 'other', entry: 'ui/other.js' },
      { slot: 'plugin-panel', entry: '../evil.js' },
      { slot: 'plugin-panel', entry: 'ui/panel.js' },
    ]);
    expect(entry).toBe('ui/panel.js');
  });

  it('resolvePluginPanelUrl 生成 app://local 且不编码穿越', () => {
    expect(resolvePluginPanelUrl('hello-world', 'ui/panel.js')).toBe('app://local/__plugins__/hello-world/ui/panel.js');
    expect(resolvePluginPanelUrl('hello-world', '../evil.js')).toBeNull();
    expect(resolvePluginPanelUrl('', 'ui/panel.js')).toBeNull();
  });
});
