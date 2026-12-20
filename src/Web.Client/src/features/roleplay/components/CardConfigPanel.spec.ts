/** 角色卡配置面板锁定态：人格只读预览、元数据可编辑、首发前提示与错误提示。 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { mount, type VueWrapper } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import { nextTick } from 'vue';

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({
      getSpaceConfig: vi.fn().mockResolvedValue({ ok: false }),
      saveSpaceConfig: vi.fn().mockResolvedValue({ ok: true }),
      listSpaceSessions: vi.fn().mockResolvedValue({ ok: true, data: [] }),
    }),
  };
});

import CardConfigPanel from '@features/roleplay/components/CardConfigPanel.vue';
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
    personalityFields: { description: '友善', personality: '温柔' },
    ...over,
  };
}

const LOCK_MESSAGE = '角色卡已锁定，如需更换请删除会话重建';

describe('角色卡配置面板锁定态', () => {
  let pinia: Pinia;
  let wrapper: VueWrapper | null = null;

  function mountPanel(): VueWrapper {
    wrapper = mount(CardConfigPanel, { global: { plugins: [pinia] } });
    return wrapper;
  }

  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    wrapper = null;
  });

  afterEach(() => {
    wrapper?.unmount();
    wrapper = null;
  });

  it('locked 后元数据四字段仍可编辑，输入写入配置快照', async () => {
    useSpaceConfigStore().config = makeConfig({ cardLocked: true, setupComplete: true });
    const w = mountPanel();

    const fields = w.findAll('[data-testid^="card-meta-"]');
    expect(fields).toHaveLength(4);
    for (const field of fields) expect(field.attributes('disabled')).toBeUndefined();

    await w.find('[data-testid="card-meta-cardDisplayName"]').setValue('锁定后改名');
    expect(useSpaceConfigStore().config?.cardDisplayName).toBe('锁定后改名');
  });

  it('locked 后人格字段保持只读预览，无输入控件', () => {
    useSpaceConfigStore().config = makeConfig({ cardLocked: true, setupComplete: true });
    const w = mountPanel();

    const block = w.find('.personality-block');
    expect(block.find('[data-testid="card-personality"]').text()).toContain('友善');
    expect(block.findAll('input, textarea')).toHaveLength(0);
  });

  it('ready 阶段显示首发前提示，locked 后隐藏', async () => {
    const store = useSpaceConfigStore();
    store.config = makeConfig({ cardLocked: false, setupComplete: true });
    const w = mountPanel();
    expect(w.find('[data-testid="card-first-message-hint"]').text()).toContain('发送首条消息后角色卡将锁定');

    store.config!.cardLocked = true;
    await nextTick();
    expect(w.find('[data-testid="card-first-message-hint"]').exists()).toBe(false);
  });

  it('锁定状态点为 lucide SVG 锁图标而非 Emoji', () => {
    useSpaceConfigStore().config = makeConfig({ cardLocked: true, setupComplete: true });
    const w = mountPanel();

    const hint = w.find('[data-testid="card-lock-hint"]');
    expect(hint.exists()).toBe(true);
    expect(hint.find('svg').exists()).toBe(true);
    expect(hint.text()).not.toContain('🔒');
  });

  it('后端拒绝的逃生路径提示可读呈现，清空后消失', async () => {
    const store = useSpaceConfigStore();
    store.config = makeConfig({ cardLocked: true, setupComplete: true });
    const w = mountPanel();
    expect(w.find('[data-testid="card-lock-error"]').exists()).toBe(false);

    store.saveError = LOCK_MESSAGE;
    await nextTick();
    expect(w.find('[data-testid="card-lock-error"]').text()).toContain(LOCK_MESSAGE);

    store.saveError = null;
    await nextTick();
    expect(w.find('[data-testid="card-lock-error"]').exists()).toBe(false);
  });
});
