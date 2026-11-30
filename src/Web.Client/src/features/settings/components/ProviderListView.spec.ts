import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import ProviderListView from './ProviderListView.vue';
import type { ProviderConfig } from '@shared/bridge/hostBridge';

function provider(id: string): ProviderConfig {
  return {
    id,
    name: `服务商 ${id}`,
    enabled: true,
    baseUrl: 'https://api.openai.com/v1',
    apiKeyEncrypted: '',
    proxyMode: 'Inherit',
    customProxy: null,
    enableCustomHeaders: false,
    customHeaders: [],
    models: [],
  } as ProviderConfig;
}

function mountList() {
  return mount(ProviderListView, {
    global: { plugins: [naive] },
    props: { providers: [provider('p1')], activeProviderId: 'p1', selectedId: 'p1' },
  });
}

describe('ProviderListView 迁移入口', () => {
  it('标题行之下渲染导出与导入两个入口按钮', () => {
    const wrapper = mountList();
    expect(wrapper.find('[data-testid="provider-export-btn"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="provider-import-btn"]').exists()).toBe(true);
  });

  it('点击导出按钮派发 export 事件', async () => {
    const wrapper = mountList();
    await wrapper.find('[data-testid="provider-export-btn"]').trigger('click');
    expect(wrapper.emitted('export')).toHaveLength(1);
  });

  it('点击导入按钮派发 import 事件', async () => {
    const wrapper = mountList();
    await wrapper.find('[data-testid="provider-import-btn"]').trigger('click');
    expect(wrapper.emitted('import')).toHaveLength(1);
  });
});
