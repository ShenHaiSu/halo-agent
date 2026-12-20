import type { Component } from 'vue';
import { CodeXml, Drama, Server, Clapperboard } from 'lucide-vue-next';

/** 模式种类，与后端 SpaceKind 枚举四值对齐。 */
export type SpaceKind = 'workbench' | 'roleplay' | 'serverCtrl' | 'multimedia';

/** 模式按钮组消费的描述符：文案、图标与排序权重。 */
export interface SpaceModeDescriptor {
  kind: SpaceKind;
  label: string;
  icon: Component;
  order: number;
  disabled?: boolean;
  disabledReason?: string;
}

/** 四模式注册表，顺序即展示权重；图标统一取 lucide 组件，禁 Emoji 与旧别名。 */
export const SPACE_MODES: readonly SpaceModeDescriptor[] = [
  { kind: 'workbench', label: '智能体', icon: CodeXml, order: 10 },
  { kind: 'roleplay', label: '角色扮演', icon: Drama, order: 20 },
  { kind: 'serverCtrl', label: '服务器控制', icon: Server, order: 30, disabled: true, disabledReason: '等待开发' },
  { kind: 'multimedia', label: '多媒体', icon: Clapperboard, order: 40, disabled: true, disabledReason: '等待开发' },
] as const;

/** 恒返回「另外三个」模式描述符，按 order 升序，供 2+1 布局消费。 */
export function switcherEntries(current: SpaceKind): SpaceModeDescriptor[] {
  return SPACE_MODES.filter((m) => m.kind !== current).sort((a, b) => a.order - b.order);
}
