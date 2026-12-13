<template>
  <n-card size="small" title="服务商网关、密钥与代理策略">
    <template #header-extra>
      <div class="flex items-center gap-2">
        <span class="text-xs text-secondary">启用该服务商</span>
        <n-switch :value="provider.enabled" size="small" @update:value="patch((p) => (p.enabled = $event))" />
      </div>
    </template>
    <div class="space-y-3">
      <div class="grid grid-cols-12 gap-3">
        <div class="col-span-5 space-y-1">
          <label class="text-xs text-secondary">服务商名称 (Name)</label>
          <n-input
            :value="provider.name"
            placeholder="例如 OpenAI / DeepSeek / 企业网关"
            size="small"
            data-testid="provider-name-input"
            @update:value="patch((p) => (p.name = $event))"
          />
        </div>
        <div class="col-span-7 space-y-1">
          <div class="flex items-center justify-between">
            <label class="text-xs text-secondary">
              API Base URL (末尾加 <code class="font-mono text-amber-300">#</code> 可禁用自动补齐 /v1)
            </label>
          </div>
          <n-input
            :value="provider.baseUrl"
            placeholder="https://api.openai.com/v1"
            size="small"
            class="font-mono text-xs"
            data-testid="provider-baseurl-input"
            @update:value="patch((p) => (p.baseUrl = $event))"
            @blur="emit('preview')"
          />
        </div>
      </div>
      <div class="setting-inset p-2 text-[11px] font-mono space-y-1 overflow-hidden">
        <div class="flex items-center justify-between gap-2 text-secondary min-w-0">
          <span class="shrink-0 mr-2">Chat 端点 (<code class="text-emerald-400">chat</code>):</span>
          <span class="text-primary select-all min-w-0 flex-1 text-right truncate" data-testid="preview-chat-endpoint">
            {{ preview?.chatEndpointUrl || chatEndpoint }}
          </span>
        </div>
        <div class="flex items-center justify-between gap-2 text-secondary min-w-0">
          <span class="shrink-0 mr-2">Responses 端点 (<code class="text-blue-400">resp</code>):</span>
          <span class="text-primary select-all min-w-0 flex-1 text-right truncate" data-testid="preview-resp-endpoint">
            {{ preview?.respEndpointUrl || respEndpoint }}
          </span>
        </div>
        <div class="flex items-center justify-between gap-2 text-secondary min-w-0">
          <span class="shrink-0 mr-2">Models 端点 (GET):</span>
          <span class="text-primary select-all min-w-0 flex-1 text-right truncate" data-testid="preview-models-endpoint">
            {{ preview?.modelsEndpointUrl || modelsEndpoint }}
          </span>
          <n-button size="tiny" secondary data-testid="goto-fetch-btn" @click="emit('goto-fetch')">去拉取 →</n-button>
        </div>
      </div>
      <div class="space-y-3">
        <div class="space-y-1" data-testid="provider-apikey-block">
          <div class="flex items-center justify-between">
            <label class="text-xs text-secondary">API Key 密钥 (Windows DPAPI 加密存储)</label>
            <n-tag :type="hasAnyKey ? 'success' : 'warning'" size="tiny" :bordered="false" class="font-mono">
              {{ keySummaryText }}
            </n-tag>
          </div>
          <n-input
            :value="newKeyInput"
            type="password"
            show-password-on="click"
            placeholder="粘贴新密钥后回车（将弹窗设置别名）"
            size="small"
            class="font-mono text-xs"
            data-testid="provider-newkey-input"
            @update:value="emit('update:new-key', $event)"
            @keyup.enter="emit('request-new-key')"
            @keydown="caps.onKeydown($event)"
            @keyup="caps.onKeyup($event)"
            @blur="caps.onBlur()"
          />
          <CapsLockHint :show="caps.capsLockOn.value" />
          <div v-if="slots.length === 0 && provider.apiKeyMasked" class="text-[11px] text-secondary" data-testid="provider-legacy-key-hint">
            检测到旧版单密钥（{{ provider.apiKeyMasked }}），保存后将自动迁移为别名 default 的槽位
          </div>
          <div v-if="slots.length > 0" class="space-y-2 pt-1" data-testid="provider-key-slots">
            <div
              v-for="slot in slots"
              :key="slot.id"
              class="flex items-center justify-between gap-2 rounded border border-subtle bg-surface px-2 py-1.5"
              :data-testid="`provider-key-slot-${slot.id}`"
            >
              <div class="min-w-0 flex-1">
                <div class="truncate text-xs font-semibold text-primary" :data-testid="`provider-key-alias-${slot.id}`">
                  {{ slot.alias }}
                </div>
              </div>
              <n-tag
                v-if="slot.id === provider.activeKeyId"
                type="success"
                size="tiny"
                :bordered="false"
                :data-testid="`provider-key-active-${slot.id}`"
              >
                当前激活
              </n-tag>
              <div class="flex shrink-0 items-center gap-1.5">
                <n-button
                  v-if="slot.id !== provider.activeKeyId"
                  size="tiny"
                  secondary
                  :data-testid="`provider-key-activate-${slot.id}`"
                  @click="emit('activate-key', slot.id)"
                >
                  设为激活
                </n-button>
                <n-popconfirm @positive-click="emit('remove-key', slot.id)">
                  <template #trigger>
                    <n-button size="tiny" type="error" ghost :data-testid="`provider-key-delete-${slot.id}`"> 删除 </n-button>
                  </template>
                  {{
                    slot.id === provider.activeKeyId ? '删除激活密钥后将自动转移到首个剩余槽，确认删除？' : '确认删除该密钥？删除后不可恢复'
                  }}
                </n-popconfirm>
              </div>
            </div>
          </div>
        </div>
        <n-modal
          :show="pendingAliasVisible"
          preset="card"
          style="width: 420px"
          title="为新密钥设置别名"
          data-testid="provider-alias-dialog"
          @close="emit('cancel-new-key')"
        >
          <div class="space-y-2">
            <div class="font-mono text-[11px] text-secondary" data-testid="provider-alias-preview">
              {{ pendingMasked }}
            </div>
            <n-input
              :value="pendingAlias"
              placeholder="别名（1-32 个字符，创建后不可重命名）"
              size="small"
              autofocus
              data-testid="provider-alias-input"
              @update:value="emit('update:pending-alias', $event)"
              @keyup.enter="emit('confirm-new-key')"
            />
            <div class="flex items-center justify-end gap-2">
              <n-button size="small" secondary data-testid="provider-alias-cancel" @click="emit('cancel-new-key')">取消</n-button>
              <n-button size="small" type="primary" data-testid="provider-alias-confirm" @click="emit('confirm-new-key')">确认</n-button>
            </div>
          </div>
        </n-modal>
        <div class="space-y-1" data-testid="provider-proxy-block">
          <label class="text-xs text-secondary">服务商代理策略 (默认继承全局)</label>
          <n-select
            :value="provider.proxyMode"
            :options="providerProxyModeOptions"
            size="small"
            data-testid="provider-proxy-mode-select"
            @update:value="onProxyMode($event)"
          />
          <div class="text-[11px] text-secondary font-mono">当前继承指向：{{ proxySummary }}</div>
        </div>
      </div>
      <div v-if="provider.proxyMode === 'Custom' && provider.customProxy" class="setting-inset p-2.5 grid grid-cols-12 gap-2.5 min-w-0">
        <div class="col-span-3 space-y-1 min-w-0">
          <label class="text-[11px] text-secondary">协议</label>
          <n-select
            :value="provider.customProxy.scheme"
            :options="proxySchemeOptions"
            size="tiny"
            @update:value="patch((p) => (p.customProxy!.scheme = $event))"
          />
        </div>
        <div class="col-span-6 space-y-1 min-w-0">
          <label class="text-[11px] text-secondary">独立代理主机</label>
          <n-input
            :value="provider.customProxy.host"
            placeholder="127.0.0.1"
            size="tiny"
            class="font-mono text-xs"
            @update:value="patch((p) => (p.customProxy!.host = $event))"
          />
        </div>
        <div class="col-span-3 space-y-1 min-w-0">
          <label class="text-[11px] text-secondary">端口</label>
          <n-input-number
            :value="provider.customProxy.port"
            :min="1"
            :max="65535"
            size="tiny"
            :show-button="false"
            class="font-mono text-xs w-full max-w-full"
            @update:value="patch((p) => (p.customProxy!.port = $event ?? 7890))"
          />
        </div>
      </div>
    </div>
  </n-card>
</template>
<script setup lang="ts">
import { computed } from 'vue';
import type { ProviderApiKeySlot, ProviderConfig, ProviderEndpointPreviewDto, ProviderProxyMode } from '@shared/bridge/hostBridge';
import { providerProxyModeOptions, proxySchemeOptions } from '../composables/providerOptions';
import { useCapsLock } from '../composables/useCapsLock';
import CapsLockHint from './CapsLockHint.vue';

const caps = useCapsLock();

const props = defineProps<{
  provider: ProviderConfig;
  apiKey: string;
  newKeyInput: string;
  pendingAliasVisible: boolean;
  pendingPlaintext: string;
  pendingAlias: string;
  preview: ProviderEndpointPreviewDto | null;
  proxySummary: string;
  chatEndpoint: string;
  respEndpoint: string;
  modelsEndpoint: string;
}>();
const emit = defineEmits<{
  change: [next: ProviderConfig];
  'update:api-key': [v: string];
  'update:new-key': [v: string];
  'update:pending-alias': [v: string];
  'request-new-key': [];
  'confirm-new-key': [];
  'cancel-new-key': [];
  'activate-key': [id: string];
  'remove-key': [id: string];
  preview: [];
  'proxy-change': [mode: ProviderProxyMode];
  'goto-fetch': [];
}>();
const slots = computed<ProviderApiKeySlot[]>(() => (Array.isArray(props.provider.apiKeySlots) ? props.provider.apiKeySlots : []));
const hasAnyKey = computed<boolean>(() => slots.value.length > 0 || !!(props.provider.hasApiKey || props.provider.apiKeyMasked));
const keySummaryText = computed<string>(() => {
  if (slots.value.length > 0) {
    const active = slots.value.find((s) => s.id === props.provider.activeKeyId) ?? slots.value[0];
    return `共 ${slots.value.length} 个密钥 · 激活 ${active?.alias || ''}`;
  }
  return props.provider.apiKeyMasked ? `已加密 (${props.provider.apiKeyMasked})` : '未设置密钥';
});
const pendingMasked = computed<string>(() => {
  const plain = props.pendingPlaintext || '';
  if (!plain) return '';
  return `待保存密钥长度 ${plain.length}，确认后加入列表（记得点保存）`;
});
function patch(fn: (p: ProviderConfig) => void): void {
  const next = JSON.parse(JSON.stringify(props.provider)) as ProviderConfig;
  fn(next);
  emit('change', next);
}
function onProxyMode(mode: ProviderProxyMode): void {
  patch((p) => {
    p.proxyMode = mode;
  });
  emit('proxy-change', mode);
}
</script>
