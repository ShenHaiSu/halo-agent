/** 右栏缺失配置门禁：发送被拦截后主动展开、切到首个缺失页签并显式高亮。 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { mount, flushPromises, type VueWrapper } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import naive from 'naive-ui';
import { nextTick } from 'vue';

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({
      getSpaceConfig: vi.fn().mockResolvedValue({ ok: false }),
      saveSpaceConfig: vi.fn().mockResolvedValue({ ok: true }),
      getGoal: vi.fn().mockResolvedValue({ ok: false }),
      listSpaceSessions: vi.fn().mockResolvedValue({ ok: true, data: [] }),
      listSubSessions: vi.fn().mockResolvedValue({ ok: true, data: [] }),
    }),
  };
});

import RightRailDrawer from '@features/shell/components/RightRailDrawer.vue';
import { haloEventBus } from '@shared/bridge/hostBridge';
import { useUiStore } from '@/stores/uiStore';
import { useSpaceStore } from '@/stores/spaceStore';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import type { SpaceConfigSnapshot } from '@features/roleplay/model/spaceConfig';

function makeConfig(over: Partial<SpaceConfigSnapshot> = {}): SpaceConfigSnapshot {
  return {
    activeCardId: 'card_1',
    setupComplete: false,
    cardLocked: false,
    cardParseable: true,
    worldbookConfirmed: false,
    eventConfirmed: false,
    worldbookSource: 'none',
    hitCount: 0,
    trimCount: 0,
    cardDisplayName: '测试角色',
    cardAvatarRef: '',
    cardTagsJson: '[]',
    cardNote: '',
    personalityFields: {},
    ...over,
  };
}

// n-drawer teleport 到 body，wrapper.find 找不到，必须查 document.body
const tabEl = (key: string): HTMLElement | null => document.body.querySelector(`[data-testid="rail-tab-${key}"]`);

describe('右栏缺失配置门禁接线', () => {
  let pinia: Pinia;
  let wrapper: VueWrapper | null = null;

  async function settle(): Promise<void> {
    await flushPromises();
    for (let i = 0; i < 3; i++) await nextTick();
  }

  function mountDrawer(): void {
    wrapper = mount(RightRailDrawer, {
      attachTo: document.body,
      global: {
        plugins: [pinia, naive],
        stubs: {
          CardConfigPanel: true,
          WorldbookConfigPanel: true,
          EventConfigPanel: true,
          GoalPanelContent: true,
          HistoryTocPanel: true,
          SubSessionRailPanel: true,
          PanelBoundary: true,
        },
      },
    });
  }

  beforeEach(() => {
    document.body.innerHTML = '';
    pinia = createPinia();
    setActivePinia(pinia);
    wrapper = null;
  });

  afterEach(() => {
    wrapper?.unmount();
    wrapper = null;
    document.body.innerHTML = '';
  });

  it('收到事件后展开右栏、切到首个缺失页签并只高亮缺失项', async () => {
    useSpaceStore().switchSpace('roleplay');
    useSpaceConfigStore().config = makeConfig();
    const ui = useUiStore();
    mountDrawer();
    await settle();

    haloEventBus.emitLocal('roleplay:config-incomplete', { missing: ['worldbook'] });
    await settle();

    expect(ui.rightRailOpen).toBe(true);
    expect(ui.rightRailTab).toBe('roleplay-worldbook');
    expect(tabEl('roleplay-worldbook')?.classList.contains('is-missing-highlight')).toBe(true);
    expect(tabEl('roleplay-card')?.classList.contains('is-missing-highlight')).toBe(false);
  });

  it('事件未携带缺失清单时从当前配置派生首个缺失页签', async () => {
    useSpaceStore().switchSpace('roleplay');
    useSpaceConfigStore().config = makeConfig({ worldbookConfirmed: true });
    const ui = useUiStore();
    mountDrawer();
    await settle();

    haloEventBus.emitLocal('roleplay:config-incomplete', {});
    await settle();

    expect(ui.rightRailOpen).toBe(true);
    expect(ui.rightRailTab).toBe('roleplay-event');
    expect(tabEl('roleplay-event')?.classList.contains('is-missing-highlight')).toBe(true);
    expect(tabEl('roleplay-worldbook')?.classList.contains('is-missing-highlight')).toBe(false);
  });

  it('配置未加载且清单缺省时按卡、书、事顺序兜底', async () => {
    useSpaceStore().switchSpace('roleplay');
    useSpaceConfigStore().config = null;
    const ui = useUiStore();
    mountDrawer();
    await settle();

    haloEventBus.emitLocal('roleplay:config-incomplete', undefined);
    await settle();

    expect(ui.rightRailTab).toBe('roleplay-card');
    expect(tabEl('roleplay-card')?.classList.contains('is-missing-highlight')).toBe(true);
    expect(tabEl('roleplay-event')?.classList.contains('is-missing-highlight')).toBe(true);
  });

  it('非角色扮演模式只展开右栏，不把编码页签改成配置页签', async () => {
    const ui = useUiStore();
    ui.rightRailTab = 'toc';
    mountDrawer();
    await settle();

    haloEventBus.emitLocal('roleplay:config-incomplete', { missing: ['card'] });
    await settle();

    expect(ui.rightRailOpen).toBe(true);
    expect(ui.rightRailTab).toBe('toc');
  });

  it('卸载后不再响应缺失配置事件', async () => {
    useSpaceStore().switchSpace('roleplay');
    useSpaceConfigStore().config = makeConfig();
    const ui = useUiStore();
    mountDrawer();
    await settle();
    wrapper?.unmount();
    wrapper = null;
    ui.rightRailOpen = false;
    ui.rightRailTab = 'roleplay-card';
    await settle();

    haloEventBus.emitLocal('roleplay:config-incomplete', { missing: ['event'] });
    await settle();

    expect(ui.rightRailOpen).toBe(false);
    expect(ui.rightRailTab).toBe('roleplay-card');
  });
});
