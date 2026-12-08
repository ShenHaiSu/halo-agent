import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { mount, flushPromises } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import { defineComponent, h, nextTick } from 'vue';
import naive, { NDialogProvider, NMessageProvider } from 'naive-ui';
import ProviderModelCatalogDialog from './ProviderModelCatalogDialog.vue';
import { useModelCatalogStore } from '@/stores/modelCatalogStore';

const bridge = vi.hoisted(() => ({
  importDiscoveredModels: vi.fn(async () => ({
    ok: true,
    data: { activeProviderId: 'provider-openai', activeModelId: 'glm-5.3', providers: [] },
  })),
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({ importDiscoveredModels: bridge.importDiscoveredModels }),
  };
});

// n-modal 默认 teleport 到 body，wrapper.find 找不到，必须查 document.body
const q = (sel: string): Element | null => document.body.querySelector(sel);
const qa = (sel: string): NodeListOf<Element> => document.body.querySelectorAll(sel);

function seedSnapshot() {
  const store = useModelCatalogStore();
  store.snapshot = {
    providerId: 'provider-openai',
    modelsUrl: 'https://api.openai.com/v1/models',
    effectiveProxySummary: 'DIRECT (No Proxy)',
    elapsedMs: 12,
    models: [
      { id: 'glm-5.3', ownedBy: 'openai', created: 1626777600, state: 'new', existsEnabled: false },
      { id: 'gpt-4o', ownedBy: 'openai', created: 1626777600, state: 'existing', existsEnabled: true },
      { id: 'gpt-6-astra', ownedBy: 'openai', created: 1626777600, state: 'ignored', existsEnabled: false },
    ],
  };
  return store;
}

function mountDialog(pinia: Pinia) {
  const Host = defineComponent({
    render() {
      return h(NDialogProvider, null, {
        default: () =>
          h(NMessageProvider, null, {
            default: () => h(ProviderModelCatalogDialog, { show: true, providerName: 'OpenAI' }),
          }),
      });
    },
  });
  return mount(Host, { attachTo: document.body, global: { plugins: [pinia, naive] } });
}

async function settle(times = 3) {
  await flushPromises();
  for (let i = 0; i < times; i++) await nextTick();
}

describe('ProviderModelCatalogDialog', () => {
  let pinia: Pinia;

  beforeEach(() => {
    document.body.innerHTML = '';
    pinia = createPinia();
    setActivePinia(pinia);
  });

  afterEach(() => {
    document.body.innerHTML = '';
  });

  it('三态标签渲染齐备', async () => {
    seedSnapshot();
    const wrapper = mountDialog(pinia);
    await settle();
    const text = document.body.textContent || '';
    expect(text).toContain('glm-5.3');
    expect(text).toContain('新增');
    expect(text).toContain('已存在');
    expect(text).toContain('已忽视');
    wrapper.unmount();
  });

  it('引入按钮写通路已解禁', async () => {
    seedSnapshot();
    const wrapper = mountDialog(pinia);
    await settle();
    expect(q('[data-testid="catalog-import"]')).not.toBeNull();
    expect(q('[data-testid="catalog-row-glm-5.3"]')).not.toBeNull();
    wrapper.unmount();
  });

  it('搜索可过滤列表', async () => {
    const store = seedSnapshot();
    const wrapper = mountDialog(pinia);
    await settle();
    store.search = 'glm';
    await settle();
    const text = document.body.textContent || '';
    expect(text).toContain('glm-5.3');
    expect(text).not.toContain('gpt-4o');
    wrapper.unmount();
  });

  it('引入成功后行翻为已存在并广播 imported', async () => {
    const store = seedSnapshot();
    const wrapper = mountDialog(pinia);
    await settle();
    store.providerId = 'provider-openai';
    store.toggle('glm-5.3');
    await settle();

    (q('[data-testid="catalog-import"]') as HTMLElement).click();
    await settle(5);

    expect(store.snapshot?.models.find((m) => m.id === 'glm-5.3')?.state).toBe('existing');
    expect(wrapper.findComponent(ProviderModelCatalogDialog).emitted('imported')).toBeTruthy();
    wrapper.unmount();
  });

  it('P2 富化：exact 行显示 badge 与采用按钮，none 行不显示', async () => {
    const store = seedSnapshot();
    store.snapshot!.models = [
      {
        id: 'gpt-4o',
        ownedBy: 'openai',
        created: 1626777600,
        state: 'new',
        existsEnabled: false,
        suggestedContextTokens: 128000,
        suggestedOutputTokens: 16384,
        suggestedVision: true,
        matchConfidence: 'exact',
        matchSource: 'openai',
      },
      { id: 'local-only', ownedBy: 'openai', created: 1626777600, state: 'new', existsEnabled: false },
    ];
    const wrapper = mountDialog(pinia);
    await settle();
    // badge 文案含上下文数字与置信度，灰字提示协议手动
    expect(q('[data-testid="catalog-enrich-badge-gpt-4o"]')?.textContent).toContain('(exact)');
    expect(q('[data-testid="catalog-adopt-gpt-4o"]')).not.toBeNull();
    expect(q('[data-testid="catalog-enrich-badge-local-only"]')).toBeNull();
    expect(q('[data-testid="catalog-adopt-local-only"]')).toBeNull();
    expect(document.body.textContent || '').toContain('models.dev 无协议信息，协议需手动确认');
    wrapper.unmount();
  });

  it('P2 富化：family 行琥珀色参考提示，点击采用走二次确认', async () => {
    const store = seedSnapshot();
    store.snapshot!.models = [
      {
        id: 'qwen3-30b',
        ownedBy: 'openai',
        created: 1626777600,
        state: 'new',
        existsEnabled: false,
        suggestedContextTokens: 256000,
        matchConfidence: 'family',
      },
    ];
    const wrapper = mountDialog(pinia);
    await settle();
    expect(q('[data-testid="catalog-enrich-badge-qwen3-30b"]')?.textContent).toContain('疑似同系列，仅供参考');
    (q('[data-testid="catalog-adopt-qwen3-30b"]') as HTMLElement).click();
    await settle(5);
    // 二次确认弹窗出现（naive dialog），确认后才广播 adopted
    expect(document.body.textContent || '').toContain('疑似同系列，仅供参考');
    const dlg = wrapper.findComponent(ProviderModelCatalogDialog);
    expect(dlg.emitted('adopted')).toBeFalsy();
    // 点确认按钮（dialog positive）
    const positive = [...qa('button')].find((b) => (b.textContent || '').includes('确认采用')) as HTMLElement | undefined;
    expect(positive).toBeTruthy();
    (positive as unknown as HTMLElement).click();
    await settle(5);
    expect(dlg.emitted('adopted')).toBeTruthy();
    wrapper.unmount();
  });
});
