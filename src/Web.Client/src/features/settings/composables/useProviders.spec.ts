import { beforeEach, describe, expect, it, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import { defineComponent } from 'vue';
import { createPinia, setActivePinia } from 'pinia';
import type { ModelConfig, ProviderConfig } from '@shared/bridge/hostBridge';
import { useProviders } from './useProviders';

const message = vi.hoisted(() => ({ warning: vi.fn(), success: vi.fn(), error: vi.fn() }));
const bridge = vi.hoisted(() => ({
  upsertProvider: vi.fn(async () => ({
    ok: true,
    data: { activeProviderId: 'p1', activeModelId: 'gpt-4o', providers: [] },
  })),
  previewProviderResolution: vi.fn(async () => ({ ok: false, data: null })),
}));

vi.mock('naive-ui', async (importOriginal) => {
  const actual = await importOriginal<typeof import('naive-ui')>();
  return { ...actual, useMessage: () => message };
});

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    supportsHostBridgeMethod: () => true,
    getHostBridge: () => ({
      upsertProvider: bridge.upsertProvider,
      previewProviderResolution: bridge.previewProviderResolution,
    }),
  };
});

function model(id: string): ModelConfig {
  return {
    id,
    displayName: '',
    protocol: 'chat',
    maxContextTokens: 128000,
    maxOutputTokens: 4096,
    enabled: true,
  } as ModelConfig;
}

function provider(models: ModelConfig[]): ProviderConfig {
  return {
    id: 'p1',
    name: '自定义 OpenAI 兼容服务商',
    enabled: true,
    baseUrl: 'https://api.openai.com/v1',
    apiKeyEncrypted: '',
    proxyMode: 'Inherit',
    customProxy: null,
    enableCustomHeaders: false,
    customHeaders: [],
    models,
  } as ProviderConfig;
}

function setupProviders(): ReturnType<typeof useProviders> {
  let api!: ReturnType<typeof useProviders>;
  const Comp = defineComponent({
    setup() {
      api = useProviders();
      return () => null;
    },
  });
  mount(Comp);
  return api;
}

describe('useProviders 模型行防呆', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    message.warning.mockClear();
    bridge.upsertProvider.mockClear();
  });

  it('新增模型行使用空 ID 占位，不再生成 model-N', () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.addModelRow();
    const last = api.editingProvider.value?.models.at(-1);
    expect(last?.id).toBe('');
  });

  it('含空模型 ID 的草稿保存被拦截且不落盘', async () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o'), model('')]));
    await api.handleSaveCurrentProvider();
    expect(message.warning).toHaveBeenCalledWith('存在未填写模型 ID 的行');
    expect(bridge.upsertProvider).not.toHaveBeenCalled();
  });
});

describe('useProviders 密钥槽', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    message.warning.mockClear();
    message.success.mockClear();
    bridge.upsertProvider.mockClear();
  });

  it('空值回车不弹框并提示先粘贴', () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.setNewKeyInput('   ');
    api.requestNewKey();
    expect(api.pendingAliasVisible.value).toBe(false);
    expect(message.warning).toHaveBeenCalledWith('请先粘贴密钥');
  });

  it('确认新增推草稿并清空输入', () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.setNewKeyInput('sk-test-plain-key-001');
    api.requestNewKey();
    expect(api.pendingAliasVisible.value).toBe(true);
    const ok = api.confirmNewKey('main');
    expect(ok).toBe(true);
    const slots = api.editingProvider.value?.apiKeySlots ?? [];
    expect(slots).toHaveLength(1);
    expect(slots[0].alias).toBe('main');
    expect(slots[0].key).toBe('sk-test-plain-key-001');
    expect(slots[0].keyMasked).toBe('未保存');
    expect(api.newKeyInput.value).toBe('');
    expect(api.editingProvider.value?.activeKeyId).toBe(slots[0].id);
  });

  it('别名空与重复被拒', () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.setNewKeyInput('sk-test-plain-key-002');
    api.requestNewKey();
    expect(api.confirmNewKey('   ')).toBe(false);
    expect(api.confirmNewKey('Main')).toBe(true);
    api.setNewKeyInput('sk-test-plain-key-003');
    api.requestNewKey();
    expect(api.confirmNewKey('main')).toBe(false);
    expect(api.editingProvider.value?.apiKeySlots).toHaveLength(1);
  });

  it('激活切换与删除激活自动转移', () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.setNewKeyInput('sk-first-key-001');
    api.requestNewKey();
    api.confirmNewKey('first');
    api.setNewKeyInput('sk-second-key-002');
    api.requestNewKey();
    api.confirmNewKey('second');
    const slots = api.editingProvider.value?.apiKeySlots ?? [];
    expect(slots).toHaveLength(2);
    const secondId = slots[1].id;
    api.activateKey(secondId);
    expect(api.editingProvider.value?.activeKeyId).toBe(secondId);
    api.removeKey(secondId);
    const rest = api.editingProvider.value?.apiKeySlots ?? [];
    expect(rest).toHaveLength(1);
    expect(api.editingProvider.value?.activeKeyId).toBe(rest[0].id);
  });

  it('保存载荷仅新槽含明文', async () => {
    const api = setupProviders();
    api.replaceEditing(provider([model('gpt-4o')]));
    api.setNewKeyInput('sk-save-key-001');
    api.requestNewKey();
    api.confirmNewKey('save');
    await api.handleSaveCurrentProvider(false);
    expect(bridge.upsertProvider).toHaveBeenCalledTimes(1);
    const calls = bridge.upsertProvider.mock.calls as unknown as Array<Array<unknown>>;
    const payload = calls[0][0] as unknown as ProviderConfig;
    expect(payload.apiKeySlots).toHaveLength(1);
    expect(payload.apiKeySlots?.[0]?.key).toBe('sk-save-key-001');
  });
});
