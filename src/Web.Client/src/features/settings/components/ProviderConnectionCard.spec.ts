import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import ProviderConnectionCard from './ProviderConnectionCard.vue';
import type { ProviderConfig } from '@shared/bridge/hostBridge';

function provider(): ProviderConfig {
  return {
    id: 'p1',
    name: 'Slot Demo',
    enabled: true,
    baseUrl: 'https://api.openai.com/v1',
    apiKeyEncrypted: '',
    proxyMode: 'Inherit',
    customProxy: null,
    enableCustomHeaders: false,
    customHeaders: [],
    models: [],
    apiKeySlots: [
      {
        id: 's1',
        alias: 'first',
        keyEncrypted: '',
        keyMasked: 'sk-****(len=20)',
        hasKey: true,
        createdAtUtc: new Date(0).toISOString(),
      },
      {
        id: 's2',
        alias: 'second',
        keyEncrypted: '',
        keyMasked: '未保存',
        hasKey: true,
        createdAtUtc: new Date(0).toISOString(),
      },
    ],
    activeKeyId: 's1',
  } as ProviderConfig;
}

describe('ProviderConnectionCard 密钥槽列表', () => {
  it('行数等于槽数且激活行有标识', () => {
    const wrapper = mount(ProviderConnectionCard, {
      global: { plugins: [naive] },
      props: {
        provider: provider(),
        apiKey: '',
        newKeyInput: '',
        pendingAliasVisible: false,
        pendingPlaintext: '',
        pendingAlias: '',
        preview: null,
        proxySummary: '',
        chatEndpoint: '',
        respEndpoint: '',
        modelsEndpoint: '',
      },
    });
    expect(wrapper.find('[data-testid="provider-key-slot-s1"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="provider-key-slot-s2"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="provider-key-active-s1"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="provider-key-active-s2"]').exists()).toBe(false);
    expect(wrapper.find('[data-testid="provider-key-alias-s1"]').text()).toBe('first');
    expect(wrapper.find('[data-testid="provider-key-masked-s1"]')?.exists?.() ?? false).toBe(false);
    expect(wrapper.html()).not.toContain('sk-****');
  });

  it('不渲染重命名入口', () => {
    const wrapper = mount(ProviderConnectionCard, {
      global: { plugins: [naive] },
      props: {
        provider: provider(),
        apiKey: '',
        newKeyInput: '',
        pendingAliasVisible: false,
        pendingPlaintext: '',
        pendingAlias: '',
        preview: null,
        proxySummary: '',
        chatEndpoint: '',
        respEndpoint: '',
        modelsEndpoint: '',
      },
    });
    expect(wrapper.html()).not.toContain('rename');
    expect(wrapper.find('[data-testid="provider-newkey-input"]').exists()).toBe(true);
  });
});
