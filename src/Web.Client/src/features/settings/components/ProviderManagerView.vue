<template>
  <div class="grid grid-cols-1 lg:grid-cols-12 gap-4 min-w-0 max-w-full overflow-x-hidden" data-testid="provider-manager-panel">
    <ProviderListView
      :providers="p.providers"
      :active-provider-id="p.activeProviderId"
      :selected-id="p.selectedProviderId"
      @select="p.selectProvider($event)"
      @add="p.handleAddNewProvider()"
      @export="openExport"
      @import="openImport"
    />
    <ProviderEditDrawer
      :provider="p.editingProvider"
      :api-key="p.apiKeyInput"
      :new-key-input="p.newKeyInput"
      :pending-alias-visible="p.pendingAliasVisible"
      :pending-plaintext="p.pendingPlaintext"
      :pending-alias="p.pendingAlias"
      :preview="p.endpointPreview"
      :proxy-summary="p.globalProxySummary"
      :chat-endpoint="p.computedChatEndpoint"
      :resp-endpoint="p.computedRespEndpoint"
      :models-endpoint="p.computedModelsEndpoint"
      :active-provider-id="p.activeProviderId"
      :active-model-id="p.activeModelId"
      :expanded-index="p.expandedModelIndex"
      :provider-count="p.providers.length"
      :testing="p.testingProvider"
      :saving="p.saving"
      :test-result="p.providerTestResult"
      :new-count="catalog.store.counts.new"
      :ignored-count="catalog.store.counts.ignored"
      :fetch-disabled="fetchDisabled"
      :fetch-tip="fetchTip"
      @update:api-key="p.setApiKey($event)"
      @update:new-key="p.setNewKeyInput($event)"
      @update:pending-alias="p.setPendingAlias($event)"
      @request-new-key="p.requestNewKey()"
      @confirm-new-key="p.confirmNewKey()"
      @cancel-new-key="p.cancelNewKey()"
      @activate-key="p.activateKey($event)"
      @remove-key="p.removeKey($event)"
      @change="p.replaceEditing($event)"
      @preview="p.refreshEndpointPreview()"
      @proxy-change="p.handleProviderProxyModeChange($event)"
      @add-header="p.addCustomHeader()"
      @add-opencode-header="p.addOpencodeSessionHeader()"
      @remove-header="p.removeCustomHeader($event)"
      @insert-var="p.insertVariableToLastHeader($event)"
      @model-toggle="p.toggleModelExpand($event)"
      @model-add="p.addModelRow()"
      @model-remove="p.removeModelRow($event)"
      @model-set-active="p.handleSetActiveModel(p.editingProvider?.id || '', $event)"
      @model-preset="(idx, field, value) => onPreset(idx, field, value)"
      @model-clear-temp="onClearTemp($event)"
      @model-vision="(idx, field, value) => onVision(idx, field, value)"
      @models-change="p.replaceModels($event)"
      @save="p.handleSaveCurrentProvider()"
      @delete="p.handleDeleteCurrentProvider()"
      @test="p.handleTestCurrentProvider()"
      @fetch-models="openCatalog"
      @goto-fetch="openCatalogFromAnchor"
    />
    <ProviderModelCatalogDialog
      :show="catalogOpen"
      :provider-name="p.editingProvider?.name || ''"
      @close="closeCatalog"
      @imported="onCatalogImported"
      @goto-headers="onGotoHeaders"
      @goto-baseurl="onGotoBaseUrl"
      @set-default="onCatalogSetDefault"
      @adopted="onCatalogAdopted"
    />
    <ProviderTransferDialog :show="transferOpen" @close="closeTransfer" />
    <n-modal
      :show="exportOpen"
      preset="card"
      style="width: 520px"
      title="导出配置"
      data-testid="provider-export-dialog"
      @close="closeExport"
    >
      <div class="space-y-2">
        <n-input
          v-model:value="exportPassword"
          type="password"
          show-password-on="click"
          placeholder="设置导出口令（留空表示仅混淆，文件不含任何密钥）"
          data-testid="export-password"
          @keydown="exportCaps.onKeydown($event)"
          @keyup="exportCaps.onKeyup($event)"
          @blur="exportCaps.onBlur()"
        />
        <CapsLockHint :show="exportCaps.capsLockOn.value" />
        <div class="text-[11px] text-secondary">导出文件不含 API Key 与代理密码；导入方需逐个服务商重新填写 Key。</div>
        <div class="flex items-center justify-end gap-2">
          <n-button size="small" secondary data-testid="export-cancel" @click="closeExport">取消</n-button>
          <n-button size="small" type="primary" :loading="exporting" data-testid="export-confirm" @click="doExport"> 导出 </n-button>
        </div>
      </div>
    </n-modal>
  </div>
</template>
<script setup lang="ts">
import { computed, reactive, ref } from 'vue';
import { useMessage } from 'naive-ui';
import ProviderListView from './ProviderListView.vue';
import ProviderEditDrawer from './ProviderEditDrawer.vue';
import ProviderModelCatalogDialog from './ProviderModelCatalogDialog.vue';
import ProviderTransferDialog from './ProviderTransferDialog.vue';
import CapsLockHint from './CapsLockHint.vue';
import { useCapsLock } from '../composables/useCapsLock';
import { useProviders } from '../composables/useProviders';
import { useModelCatalog } from '../composables/useModelCatalog';
import { applyEnrichSuggestion } from '../composables/modelsDevEnrich';
import { useConfigStore } from '@/stores/configStore';
import { useProviderTransferStore } from '@/stores/providerTransferStore';
import { getHostBridge, type DiscoveredProviderModel } from '@shared/bridge/hostBridge';
import { setVisionField, type VisionField } from '../composables/providerOptions';

const p = reactive(useProviders());
const catalog = useModelCatalog();
const configStore = useConfigStore();
const transfer = useProviderTransferStore();
const message = useMessage();
const catalogOpen = ref(false);
const transferOpen = ref(false);
const exportOpen = ref(false);
const exportPassword = ref('');
const exporting = ref(false);
const exportCaps = useCapsLock();

function openImport(): void {
  transfer.reset();
  transferOpen.value = true;
}

function closeTransfer(): void {
  transferOpen.value = false;
  transfer.reset();
}

function openExport(): void {
  exportPassword.value = '';
  exportOpen.value = true;
}

function closeExport(): void {
  exportOpen.value = false;
}

async function doExport(): Promise<void> {
  exporting.value = true;
  try {
    const res = await getHostBridge().exportProviders(exportPassword.value);
    if (res.ok && res.data) {
      message.success(`导出完成：${res.data}`);
      exportOpen.value = false;
    } else if (res.code === 'EXPORT_CANCELLED') {
      exportOpen.value = false;
    } else {
      message.error(res.message || '导出失败');
    }
  } catch (err) {
    message.error(err instanceof Error ? err.message : String(err));
  } finally {
    exporting.value = false;
  }
}
const fetchDisabled = computed(() => {
  if (!p.editingProvider) return true;
  if (!p.catalogSupported) return true;
  const baseUrl = (p.editingProvider.baseUrl || '').trim();
  if (!baseUrl) return true;
  return catalog.store.loading;
});
const fetchTip = computed(() => {
  if (!p.editingProvider) return '请先选择服务商';
  if (!p.catalogSupported) return '宿主过旧，请升级';
  if (!(p.editingProvider.baseUrl || '').trim()) return '请先填写 BaseURL';
  return '拉取供应商模型';
});
async function openCatalog(): Promise<void> {
  if (fetchDisabled.value || !p.editingProvider) return;
  catalogOpen.value = true;
  await catalog.open(p.editingProvider.id, p.editingProvider.models);
}
async function openCatalogFromAnchor(): Promise<void> {
  if (fetchDisabled.value || !p.editingProvider) return;
  try {
    document.querySelector('[data-testid="provider-model-list-card"]')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  } catch {
    // 滚动失败不阻塞开弹窗
  }
  catalogOpen.value = true;
  await catalog.open(p.editingProvider.id, p.editingProvider.models);
}
function closeCatalog(): void {
  catalogOpen.value = false;
  catalog.close();
}
async function onCatalogImported(): Promise<void> {
  catalogOpen.value = false;
  // 先换 providersDoc（抽屉与徽标真数），再带草稿重拉目录做二次确认
  await configStore.refreshProvidersConfig();
  await catalog.store.fetch(catalog.store.providerId || p.editingProvider?.id || '', p.editingProvider?.models);
  await p.refreshEndpointPreview();
}
async function onCatalogSetDefault(modelId: string): Promise<void> {
  if (!p.editingProvider) return;
  const providerId = p.editingProvider.id;
  catalogOpen.value = false;
  catalog.close();
  await p.handleSetActiveModel(providerId, modelId);
}
/** P2 一键采用：把 Discovered 建议值写入 editingProvider 草稿（protocol 永不动），不落盘；用户点保存才落盘。 */
function onCatalogAdopted(payload: { modelId: string; discovered: DiscoveredProviderModel }): void {
  const provider = p.editingProvider;
  if (!provider) {
    message.warning('请先选择服务商');
    return;
  }
  const key = String(payload?.modelId ?? '')
    .trim()
    .toLowerCase();
  if (!key) return;
  const disc = payload.discovered;
  const target = provider.models.find(
    (m) =>
      String(m?.id ?? '')
        .trim()
        .toLowerCase() === key
  );
  if (target) {
    const before = target.protocol;
    const changed = applyEnrichSuggestion(target, disc);
    // 硬兜底：protocol 永远手动，helpers 再怎么改也不许动协议。
    target.protocol = before;
    if (!changed.length) message.warning('该行暂无可采用的建议值');
    else message.success(`已采用推荐值：${changed.join('、')}（协议未改动，记得点保存）`);
    return;
  }
  // 草稿里还没有这一行：先建一行再采用（沿用新建行魔法数，P3 Import 接管前保持同源）。
  const fresh = {
    id: disc.id,
    displayName: disc.id,
    protocol: 'chat' as const,
    maxContextTokens: 128000,
    maxOutputTokens: 4096,
    temperature: 0.2,
    enabled: true,
    supportsVision: false,
    maxImagesPerTurn: 4,
    visionDetail: 'high',
    includeReasoningInHistory: true,
  };
  const changed = applyEnrichSuggestion(fresh as never, disc);
  void changed;
  fresh.protocol = 'chat';
  provider.models.push(fresh as never);
  p.expandedModelIndex = provider.models.length - 1;
  message.success(`已新建草稿行并采用推荐值：${disc.id}（协议为 chat，需手动确认，记得点保存）`);
}
function flashHeadersCard(): void {
  const card = document.querySelector('[data-testid="provider-headers-card"]');
  if (!card) return;
  card.classList.add('catalog-flash');
  setTimeout(() => card.classList.remove('catalog-flash'), 1600);
}
function onGotoHeaders(): void {
  catalogOpen.value = false;
  catalog.close();
  flashHeadersCard();
}
function onGotoBaseUrl(): void {
  catalogOpen.value = false;
  catalog.close();
  const input = document.querySelector<HTMLInputElement>('[data-testid="provider-baseurl-input"] input');
  if (input) {
    input.focus();
    input.select();
  }
}
function onPreset(idx: number, field: 'maxContextTokens' | 'maxOutputTokens', value: number): void {
  const mdl = p.editingProvider?.models[idx];
  if (mdl) p.setPreset(mdl, field, value);
}
function onClearTemp(idx: number): void {
  const mdl = p.editingProvider?.models[idx];
  if (mdl) mdl.temperature = null;
}
function onVision(idx: number, field: VisionField, value: unknown): void {
  const mdl = p.editingProvider?.models[idx];
  if (mdl) setVisionField(mdl, field, value);
}
</script>
