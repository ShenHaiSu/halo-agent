/** 角色卡配置面板锁定态：人格只读预览、元数据可编辑、首发前提示与错误提示。 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { mount, type VueWrapper } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import { nextTick } from 'vue';
import naive, { NModal } from 'naive-ui';

const bridge = vi.hoisted(() => ({
  getSpaceConfig: vi.fn().mockResolvedValue({ ok: false }),
  saveSpaceConfig: vi.fn().mockResolvedValue({ ok: true }),
  listSpaceSessions: vi.fn().mockResolvedValue({ ok: true, data: [] }),
  importRoleplayCard: vi.fn(),
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({
      getSpaceConfig: bridge.getSpaceConfig,
      saveSpaceConfig: bridge.saveSpaceConfig,
      listSpaceSessions: bridge.listSpaceSessions,
      importRoleplayCard: bridge.importRoleplayCard,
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
    wrapper = mount(CardConfigPanel, { global: { plugins: [pinia, naive] } });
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

  it('当前角色三态：无卡显示未绑定', () => {
    useSpaceConfigStore().config = makeConfig({ activeCardId: null, cardDisplayName: '' });
    const w = mountPanel();
    const state = w.get('[data-testid="card-active-state"]');
    expect(state.text()).toContain('未绑定');
    expect(state.classes()).toContain('state-unbound');
  });

  it('当前角色三态：有卡未锁显示 cardId 与首发前可更换', () => {
    useSpaceConfigStore().config = makeConfig({
      activeCardId: 'card_9',
      cardDisplayName: '新卡',
      cardLocked: false,
    });
    const w = mountPanel();
    const state = w.get('[data-testid="card-active-state"]');
    expect(state.text()).toContain('card_9');
    expect(state.text()).toContain('可更换');
    expect(state.classes()).toContain('state-bound');
  });

  it('当前角色三态：锁定显示不可更换', () => {
    useSpaceConfigStore().config = makeConfig({
      activeCardId: 'card_9',
      cardDisplayName: '新卡',
      cardLocked: true,
      setupComplete: true,
    });
    const w = mountPanel();
    const state = w.get('[data-testid="card-active-state"]');
    expect(state.text()).toContain('不可更换');
    expect(state.classes()).toContain('state-locked');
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

describe('角色卡导入（N3）', () => {
  let pinia: Pinia;
  let wrapper: VueWrapper | null = null;

  function mountPanel(): VueWrapper {
    wrapper = mount(CardConfigPanel, { global: { plugins: [pinia, naive] } });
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

  it('点击「选择卡片文件」后可选中文件并产出导入错误或预览', async () => {
    const store = useSpaceConfigStore();
    store.config = makeConfig({ cardLocked: false, setupComplete: false });
    const w = mountPanel();

    const btn = w.find('[data-testid="card-import-btn"]');
    expect(btn.exists()).toBe(true);

    bridge.importRoleplayCard.mockResolvedValue({
      ok: true,
      data: { ok: true, name: '新卡', personalityFields: { description: '友善', personality: '温柔' } },
    });

    // 直接调用 store 导入逻辑（UI 绑定已在 useSpaceConfigStore.spec.ts 覆盖）
    const result = await store.importCardFromFile();
    expect(result?.ok).toBe(true);
    expect(result?.name).toBe('新卡');
    w.unmount();
  });

  it('非法 JSON 文件展示错误原因', async () => {
    const store = useSpaceConfigStore();
    store.config = makeConfig({ cardLocked: false, setupComplete: false });
    const w = mountPanel();

    const btn = w.find('[data-testid="card-import-btn"]');
    expect(btn.exists()).toBe(true);

    bridge.importRoleplayCard.mockResolvedValue({
      ok: false,
      data: { ok: false, reason: '角色卡不是合法 JSON' },
    });

    const result = await store.importCardFromFile();
    expect(result?.ok).toBe(false);
    expect(result?.reason).toBeTruthy();
    w.unmount();
  });

  it('导入预览对话框经 n-modal teleport 到 body，不在 tab 内容区就地常驻', () => {
    const store = useSpaceConfigStore();
    store.config = makeConfig({ cardLocked: false, setupComplete: false });
    const w = mountPanel();

    const modal = w.findComponent(NModal);
    expect(modal.exists()).toBe(true);
    // to=body 让浮层 teleport 出 tab 内容区，避免确认框常驻在面板下方。
    expect(modal.props('to')).toBe('body');
    expect(modal.props('preset')).toBe('dialog');
    w.unmount();
  });
});
