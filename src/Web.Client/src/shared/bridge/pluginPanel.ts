/**
 * 插件 UI 面板资源解析（纯函数，便于单测）。
 * 只接受 plugin-panel 槽位的相对 entry；拒绝 ../、绝对路径、盘符与非法扩展名。
 */

export const PLUGIN_PANEL_SLOT = 'plugin-panel';
const ALLOWED_EXTENSIONS = ['.js', '.mjs', '.ts', '.vue'];

/** UI 声明的最小结构（与后端 PluginUiViewDto 对应）。 */
export interface PluginPanelTarget {
  slot: string;
  entry: string;
}

/** entry 安全复核（与后端 PluginUiRegistry.IsSafeEntry 同规则）。 */
export function isSafePluginEntry(entry: string | undefined | null): boolean {
  if (!entry || !entry.trim()) return false;
  if (entry.includes('..')) return false;
  if (entry.startsWith('/') || entry.startsWith('\\')) return false;
  if (entry.includes(':')) return false;
  const lower = entry.toLowerCase();
  return ALLOWED_EXTENSIONS.some((ext) => lower.endsWith(ext));
}

/** 从插件详情的 ui 声明中找到唯一受支持的 plugin-panel entry。 */
export function findPanelEntry(ui: PluginPanelTarget[] | undefined | null): string | null {
  if (!ui) return null;
  const hit = ui.find((item) => item.slot?.toLowerCase() === PLUGIN_PANEL_SLOT && isSafePluginEntry(item.entry));
  return hit?.entry ?? null;
}

/**
 * 解析插件面板资源 URL。插件资源由宿主静态通道映射到 app://local/__plugins__/<id>/<entry>，
 * 禁止 file://；运行时路径交给 Vite 忽略静态解析。
 */
export function resolvePluginPanelUrl(pluginId: string, entry: string): string | null {
  if (!pluginId || !isSafePluginEntry(entry)) return null;
  return `app://local/__plugins__/${encodeURIComponent(pluginId)}/${entry}`;
}
