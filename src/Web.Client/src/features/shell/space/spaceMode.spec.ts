import { describe, expect, it } from 'vitest';
import type { Component } from 'vue';
import { CodeXml, Drama, Server, Clapperboard } from 'lucide-vue-next';
import { SPACE_MODES, switcherEntries, type SpaceKind } from './spaceMode';

const ALL_KINDS: SpaceKind[] = ['workbench', 'roleplay', 'serverCtrl', 'multimedia'];

describe('模式描述符注册表', () => {
  it('四项模式 kind/label/order 与业务口径一致', () => {
    expect(SPACE_MODES.map((m) => m.kind)).toEqual(ALL_KINDS);
    expect(SPACE_MODES.map((m) => m.label)).toEqual(['智能体', '角色扮演', '服务器控制', '多媒体']);
    expect(SPACE_MODES.map((m) => m.order)).toEqual([10, 20, 30, 40]);
  });

  it('serverCtrl 与 multimedia 标记 disabled 且原因一致，workbench/roleplay 未标记', () => {
    const serverCtrl = SPACE_MODES.find((m) => m.kind === 'serverCtrl');
    const multimedia = SPACE_MODES.find((m) => m.kind === 'multimedia');
    expect(serverCtrl?.disabled).toBe(true);
    expect(serverCtrl?.disabledReason).toBe('等待开发');
    expect(multimedia?.disabled).toBe(true);
    expect(multimedia?.disabledReason).toBe('等待开发');
    expect(SPACE_MODES.find((m) => m.kind === 'workbench')?.disabled).toBeUndefined();
    expect(SPACE_MODES.find((m) => m.kind === 'roleplay')?.disabled).toBeUndefined();
  });

  it('switcherEntries 返回的项携带 disabled 标记', () => {
    const entries = switcherEntries('workbench');
    const serverCtrl = entries.find((m) => m.kind === 'serverCtrl');
    expect(serverCtrl?.disabled).toBe(true);
    const roleplay = entries.find((m) => m.kind === 'roleplay');
    expect(roleplay?.disabled).toBeUndefined();
  });

  it('图标均为 lucide 组件而非字符串或 Emoji', () => {
    const lucideIcons: Component[] = [CodeXml, Drama, Server, Clapperboard];
    SPACE_MODES.forEach((m, i) => {
      expect(typeof m.icon).not.toBe('string');
      expect(m.icon).toBe(lucideIcons[i]);
    });
  });

  it.each(ALL_KINDS)('switcherEntries(%s) 恒返回另外三个且按 order 升序', (current) => {
    const entries = switcherEntries(current);
    expect(entries).toHaveLength(3);
    expect(entries.map((m) => m.kind)).toEqual(ALL_KINDS.filter((k) => k !== current));
    const orders = entries.map((m) => m.order);
    expect(orders).toEqual([...orders].sort((a, b) => a - b));
  });
});
