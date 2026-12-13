<template>
  <n-modal :show="show" preset="card" style="width: 720px" title="导入配置" data-testid="provider-transfer-dialog" @close="emit('close')">
    <div class="space-y-3">
      <div class="flex items-center gap-2 text-[11px] text-secondary">
        <n-tag size="small" :bordered="false" :type="store.step === 1 ? 'info' : 'default'">1 选择文件</n-tag>
        <n-tag size="small" :bordered="false" :type="store.step === 2 ? 'info' : 'default'">2 输入口令</n-tag>
        <n-tag size="small" :bordered="false" :type="store.step === 3 ? 'info' : 'default'">3 填 Key 与模型</n-tag>
        <n-tag size="small" :bordered="false" :type="store.step === 4 ? 'success' : 'default'">4 完成</n-tag>
      </div>

      <div v-if="store.errorMessage" class="text-xs" data-testid="transfer-error">
        <span class="text-rose-400">{{ store.errorMessage }}</span>
        <span v-if="store.errorCode" class="ml-2 font-mono text-secondary">{{ store.errorCode }}</span>
      </div>

      <div v-if="store.step === 1" class="space-y-2">
        <n-input v-model:value="filePathModel" readonly placeholder="尚未选择导出文件" data-testid="transfer-file-path">
          <template #prefix>
            <FolderOpen class="w-3.5 h-3.5" />
          </template>
        </n-input>
        <div class="flex items-center gap-2">
          <n-button size="small" secondary :loading="store.loading" data-testid="transfer-browse" @click="onBrowse"> 浏览… </n-button>
          <n-button size="small" type="primary" :disabled="!store.filePath" data-testid="transfer-next-password" @click="store.goStep(2)">
            下一步
          </n-button>
        </div>
      </div>

      <div v-else-if="store.step === 2" class="space-y-2">
        <n-input
          v-model:value="passwordModel"
          type="password"
          show-password-on="click"
          placeholder="输入导出时设置的口令（留空表示仅混淆）"
          data-testid="transfer-password"
          @keydown="passwordCaps.onKeydown($event)"
          @keyup="passwordCaps.onKeyup($event)"
          @blur="passwordCaps.onBlur()"
        />
        <CapsLockHint :show="passwordCaps.capsLockOn.value" />
        <div class="text-[11px] text-secondary">口令不会落盘，仅本次解密使用；未设置口令的导出文件仅做混淆，请勿用于敏感环境。</div>
        <div class="flex items-center gap-2">
          <n-button size="small" secondary data-testid="transfer-back-file" @click="store.goStep(1)">上一步</n-button>
          <n-button size="small" type="primary" :loading="store.loading" data-testid="transfer-decrypt" @click="onDecode"> 解密 </n-button>
        </div>
      </div>

      <div v-else-if="store.step === 3 && store.manifest" class="space-y-3">
        <div class="text-[11px] text-secondary">
          来源 {{ store.manifest.sourceMachine }} · 导出于 {{ store.manifest.exportedAtUtc }} · 用量 {{ store.manifest.usageRowCount }} 行
        </div>
        <div class="max-h-[360px] space-y-2 overflow-auto pr-1">
          <div
            v-for="provider in store.providers"
            :key="provider.tempId"
            class="setting-option space-y-1.5 p-2"
            :data-testid="`transfer-provider-${provider.tempId}`"
          >
            <div class="flex items-center justify-between gap-2">
              <div class="min-w-0">
                <div class="truncate text-xs font-semibold text-primary">{{ provider.name }}</div>
                <div class="truncate font-mono text-[11px] text-secondary">{{ provider.baseUrl }}</div>
                <div class="truncate text-[11px] text-secondary">代理 {{ provider.proxySummary }}</div>
              </div>
              <n-tag size="small" :bordered="false" :type="provider.enabled ? 'success' : 'default'">
                {{ provider.enabled ? '启用' : '停用' }}
              </n-tag>
            </div>
            <n-input
              :value="store.apiKeyByTempId[provider.tempId] ?? ''"
              type="password"
              show-password-on="click"
              size="small"
              placeholder="填写该服务商的 API Key"
              :data-testid="`transfer-apikey-${provider.tempId}`"
              @update:value="(v: string) => store.setApiKey(provider.tempId, v)"
              @keydown="apiKeyCaps.onKeydown($event)"
              @keyup="apiKeyCaps.onKeyup($event)"
              @blur="apiKeyCaps.onBlur()"
            />
            <CapsLockHint :show="apiKeyCaps.capsLockOn.value" />
            <div class="flex items-center justify-between">
              <span class="text-[11px] text-secondary">模型（{{ provider.models.length }}）</span>
              <div class="flex items-center gap-1.5">
                <n-button
                  size="tiny"
                  quaternary
                  :data-testid="`transfer-select-all-${provider.tempId}`"
                  @click="store.setAllModels(provider.tempId, true)"
                >
                  全选
                </n-button>
                <n-button
                  size="tiny"
                  quaternary
                  :data-testid="`transfer-clear-all-${provider.tempId}`"
                  @click="store.setAllModels(provider.tempId, false)"
                >
                  全不选
                </n-button>
              </div>
            </div>
            <div class="space-y-1">
              <div
                v-for="model in provider.models"
                :key="model.id"
                class="flex items-center gap-2"
                :data-testid="`transfer-model-${provider.tempId}-${model.id}`"
              >
                <n-checkbox
                  :checked="isModelChecked(provider.tempId, model.id)"
                  @update:checked="(v: boolean) => store.toggleModel(provider.tempId, model.id, v)"
                />
                <span class="min-w-0 flex-1 truncate font-mono text-xs">{{ model.id }}</span>
                <n-tag v-if="model.relation === 'new'" type="info" size="small" :bordered="false">新增</n-tag>
                <n-tag v-else type="success" size="small" :bordered="false">
                  已存在{{ model.localEnabled ? '·已启用' : '·已停用' }}·取消勾选=保留本地
                </n-tag>
              </div>
            </div>
          </div>
          <div class="text-[11px] text-secondary">导入的单密钥将落到别名 default 的首槽并激活；多 Key 迁移二期再支持。</div>
          <div class="text-[11px] text-secondary">重复导入同一文件不会翻倍用量（按 request_id 去重）。</div>
        </div>
        <div
          v-if="store.uncheckedOverlapCount > 0"
          class="rounded border border-amber-500/40 bg-amber-500/10 px-2 py-1 text-[11px] text-amber-400"
          data-testid="transfer-unchecked-warning"
        >
          有 {{ store.uncheckedOverlapCount }} 个本地模型未勾选，导入后将保留本地版本。
        </div>
        <div class="flex items-center justify-end gap-2">
          <n-button size="small" secondary data-testid="transfer-back-password" @click="store.goStep(2)">上一步</n-button>
          <n-popconfirm @positive-click="onApply">
            <template #trigger>
              <n-button size="small" type="primary" :disabled="!store.canApply" :loading="store.loading" data-testid="transfer-apply">
                确认导入
              </n-button>
            </template>
            确认导入将覆盖已勾选的模型，未勾选的本地模型保留，是否继续？
          </n-popconfirm>
        </div>
      </div>

      <div v-else-if="store.step === 4" class="space-y-2">
        <div class="text-xs text-primary">导入完成，已覆盖 {{ store.lastAppliedCount }} 个服务商。</div>
        <div v-if="store.lastAppliedMessage" class="text-[11px] text-secondary" data-testid="transfer-applied-message">
          {{ store.lastAppliedMessage }}
        </div>
        <div class="flex items-center justify-end gap-2">
          <n-button size="small" type="primary" data-testid="transfer-finish" @click="emit('close')">完成</n-button>
        </div>
      </div>
    </div>
  </n-modal>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import { FolderOpen } from 'lucide-vue-next';
import { useMessage } from 'naive-ui';
import { useProviderTransferStore } from '@/stores/providerTransferStore';
import { useCapsLock } from '../composables/useCapsLock';
import CapsLockHint from './CapsLockHint.vue';

const props = defineProps<{ show: boolean }>();
const emit = defineEmits<{ close: [] }>();
const store = useProviderTransferStore();
const message = useMessage();
const passwordCaps = useCapsLock();
const apiKeyCaps = useCapsLock();

const filePathModel = computed({
  get: () => store.filePath,
  set: (v: string) => store.setFilePath(v),
});
const passwordModel = computed({
  get: () => store.password,
  set: (v: string) => store.setPassword(v),
});

function isModelChecked(tempId: string, modelId: string): boolean {
  return (store.importedByTempId[tempId] ?? []).includes(modelId);
}

async function onBrowse(): Promise<void> {
  const res = await store.chooseFile();
  if (!res.ok) message.error(res.message || '选择文件失败');
}

async function onDecode(): Promise<void> {
  const res = await store.decode();
  if (!res.ok) message.error(res.message || '解密失败');
}

async function onApply(): Promise<void> {
  const res = await store.apply();
  if (res.ok) {
    message.success(store.lastAppliedMessage || `导入完成，已覆盖 ${store.lastAppliedCount} 个服务商`);
  } else {
    message.error(res.message || '导入失败');
  }
}

void props;
</script>
