<template>
  <div class="card-config" data-testid="card-config-panel">
    <div class="panel-head">
      <h3 class="panel-title">角色卡</h3>
      <span v-if="locked" class="lock-hint" data-testid="card-lock-hint">
        <Lock class="lock-icon" :size="14" />
        已锁定，人格字段不可编辑
      </span>
    </div>

    <div class="panel-body">
      <div class="import-block">
        <n-button size="small" :data-testid="`card-import-btn`" @click="importCard"> 选择卡片文件 </n-button>
      </div>

      <div v-if="importError" class="import-error" data-testid="card-import-error" role="alert">
        {{ importError }}
      </div>

      <div class="summary-block">
        <span class="field-caption">当前角色</span>
        <span class="card-name" :class="`state-${activeCardState.kind}`" data-testid="card-active-state">
          {{ activeCardState.text }}
        </span>
      </div>

      <div v-if="ready" class="ready-hint" data-testid="card-first-message-hint" role="status">发送首条消息后角色卡将锁定</div>

      <div v-if="saveError" class="lock-error" data-testid="card-lock-error" role="alert">
        <Lock class="lock-icon" :size="14" />
        <span>{{ saveError }}</span>
      </div>

      <div v-if="badPreview" class="preview-warning" data-testid="card-bad-preview" role="alert">
        <span class="warning-title">导入预览未通过，当前会话未改动</span>
        <span class="warning-reason">{{ badPreview.reason }}</span>
      </div>

      <section class="personality-block">
        <div class="section-head">
          <span class="field-caption">人格字段 · 锁定预告</span>
        </div>
        <p class="hint-text">以下为只读预览，配置完成后随角色卡锁定，当前不可编辑。</p>
        <div v-if="personality.length" class="personality-list" data-testid="card-personality">
          <div v-for="[name, value] in personality" :key="name" class="personality-row">
            <span class="personality-key">{{ name }}</span>
            <span class="personality-value">{{ value }}</span>
          </div>
        </div>
        <div v-else class="empty-line">暂无可预览的人格字段</div>
      </section>

      <section class="meta-block">
        <div class="section-head">
          <span class="field-caption">元数据（保存在会话配置中）</span>
        </div>
        <label v-for="field in metaFields" :key="field.key" class="meta-field">
          <span class="meta-label">{{ field.label }}</span>
          <textarea
            v-if="field.multiline"
            class="meta-input"
            rows="2"
            :value="store.config?.[field.key] ?? ''"
            :placeholder="field.placeholder"
            :data-testid="`card-meta-${field.key}`"
            @input="onMeta(field.key, $event)"
          />
          <input
            v-else
            class="meta-input"
            type="text"
            :value="store.config?.[field.key] ?? ''"
            :placeholder="field.placeholder"
            :data-testid="`card-meta-${field.key}`"
            @input="onMeta(field.key, $event)"
          />
        </label>
      </section>
    </div>

    <n-modal
      v-model:show="showImportDialog"
      preset="dialog"
      title="导入角色卡预览"
      positive-text="确认导入"
      negative-text="取消"
      to="body"
      :auto-focus="false"
      @positive-click="confirmImport"
      @negative-click="cancelImport"
    >
      <div v-if="importPreview" class="import-preview">
        <div class="import-card-name">{{ importPreview.name }}</div>
        <div v-if="importPreview.personalityFields" class="import-personality">
          <div v-for="(value, key) in importPreview.personalityFields" :key="key" class="import-personality-row">
            <span class="import-personality-key">{{ key }}</span>
            <span class="import-personality-value">{{ value }}</span>
          </div>
        </div>
        <div v-else class="import-personality-empty">未识别到人格字段</div>
      </div>
    </n-modal>
  </div>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue';
import { Lock } from 'lucide-vue-next';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import type { CardPreviewResult } from '@features/roleplay/utils/cardPreview';

type MetaField = 'cardDisplayName' | 'cardAvatarRef' | 'cardTagsJson' | 'cardNote';

interface MetaFieldDefinition {
  key: MetaField;
  label: string;
  placeholder: string;
  multiline: boolean;
}

const store = useSpaceConfigStore();

const showImportDialog = ref(false);
const importError = ref<string | null>(null);
const importPreview = ref<CardPreviewResult | null>(null);

async function importCard(): Promise<void> {
  importError.value = null;
  const result = await store.importCardFromFile();
  if (!result || !result.ok) {
    importError.value = result?.reason ?? '导入失败';
    importPreview.value = null;
    return;
  }
  importPreview.value = result;
  showImportDialog.value = true;
}

function confirmImport(): void {
  store.applyCardPreview();
  // 确认导入即落库：把卡绑定与元数据写回宿主，供发送门禁与后端 preflight 放行。
  void store.saveConfig();
  showImportDialog.value = false;
  importPreview.value = null;
}

function cancelImport(): void {
  showImportDialog.value = false;
  importPreview.value = null;
}

const metaFields: MetaFieldDefinition[] = [
  { key: 'cardDisplayName', label: '显示名称', placeholder: '角色卡显示名称', multiline: false },
  { key: 'cardAvatarRef', label: '头像引用', placeholder: '头像资源引用', multiline: false },
  { key: 'cardTagsJson', label: '标签（JSON）', placeholder: '["标签一","标签二"]', multiline: false },
  { key: 'cardNote', label: '备注', placeholder: '关于这张卡的备注', multiline: true },
];

const locked = computed(() => store.config?.cardLocked ?? false);
const ready = computed(() => store.config?.setupComplete === true && !locked.value);
const saveError = computed(() => store.saveError);
const badPreview = computed(() => (store.preview && !store.preview.ok ? store.preview : null));
interface ActiveCardState {
  kind: 'unbound' | 'bound' | 'locked';
  text: string;
}

const activeCardState = computed<ActiveCardState>(() => {
  const cfg = store.config;
  if (!cfg?.activeCardId) return { kind: 'unbound', text: '未绑定角色卡' };
  const name = cfg.cardDisplayName || cfg.activeCardId;
  if (cfg.cardLocked) return { kind: 'locked', text: `已锁定 · ${name} · 不可更换` };
  return { kind: 'bound', text: `已绑定 · ${name}（${cfg.activeCardId}）· 首发前可更换` };
});
const personality = computed(() => Object.entries(store.config?.personalityFields ?? {}));

function onMeta(field: MetaField, event: Event): void {
  const cfg = store.config;
  if (!cfg) return;
  const patch = {
    cardDisplayName: cfg.cardDisplayName,
    cardAvatarRef: cfg.cardAvatarRef,
    cardTagsJson: cfg.cardTagsJson,
    cardNote: cfg.cardNote,
  };
  patch[field] = (event.target as HTMLInputElement | HTMLTextAreaElement).value;
  store.updateMetadata(patch);
}
</script>

<style scoped>
.card-config,
.panel-body {
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
}
.card-config {
  flex: 1 1 auto;
  height: 100%;
}
.panel-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex: 0 0 auto;
  padding-bottom: 6px;
  border-bottom: 1px solid var(--border-subtle);
}
.panel-title {
  margin: 0;
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
}
.lock-hint {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11px;
  color: var(--text-secondary);
  white-space: nowrap;
}
.lock-icon {
  color: var(--color-error);
}
.ready-hint {
  font-size: 11px;
  color: var(--text-secondary);
  overflow-wrap: anywhere;
}
.lock-error {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 6px 8px;
  border: 1px solid var(--color-error);
  border-radius: 6px;
  font-size: 11px;
  color: var(--color-error);
  overflow-wrap: anywhere;
}
.panel-body {
  flex: 1 1 auto;
  overflow: auto;
  gap: 12px;
  padding-top: 10px;
}
.field-caption,
.warning-reason,
.empty-line,
.meta-label,
.hint-text {
  font-size: 11px;
  color: var(--text-secondary);
}
.summary-block {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}
.card-name {
  font-size: 14px;
  font-weight: 600;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}
.card-name.state-unbound,
.card-name.state-locked {
  color: var(--text-secondary);
}
.preview-warning {
  display: flex;
  flex-direction: column;
  gap: 2px;
  padding: 8px 10px;
  border: 1px solid var(--color-error);
  border-radius: 6px;
  overflow-wrap: anywhere;
}
.warning-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--color-error);
}
.hint-text {
  margin: 0 0 6px;
  overflow-wrap: anywhere;
}
.personality-list {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 6px 8px;
  border: 1px solid var(--border-subtle);
  border-radius: 6px;
  background: var(--bg-surface);
}
.personality-row {
  display: flex;
  gap: 8px;
  min-width: 0;
  font-size: 12px;
}
.personality-key {
  flex: 0 0 auto;
  color: var(--accent-primary);
}
.personality-value {
  min-width: 0;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}
.meta-block {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.meta-field {
  display: flex;
  flex-direction: column;
  gap: 3px;
  min-width: 0;
}
.meta-input {
  width: 100%;
  box-sizing: border-box;
  padding: 5px 7px;
  border: 1px solid var(--border-subtle);
  border-radius: 5px;
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12px;
  resize: vertical;
  overflow-wrap: anywhere;
}
.import-block {
  display: flex;
  gap: 8px;
  align-items: center;
  margin-bottom: 8px;
}
.import-error {
  padding: 6px 8px;
  border: 1px solid var(--color-error);
  border-radius: 6px;
  font-size: 11px;
  color: var(--color-error);
  background: var(--color-error) / 5%;
  margin-bottom: 8px;
  overflow-wrap: anywhere;
}
.import-preview {
  display: flex;
  flex-direction: column;
  gap: 8px;
  font-size: 12px;
}
.import-card-name {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  overflow-wrap: anywhere;
}
.import-personality {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 6px 8px;
  border: 1px solid var(--border-subtle);
  border-radius: 6px;
  background: var(--bg-surface);
}
.import-personality-row {
  display: flex;
  gap: 8px;
  font-size: 11px;
}
.import-personality-key {
  flex: 0 0 auto;
  color: var(--accent-primary);
}
.import-personality-value {
  min-width: 0;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}
.import-personality-empty {
  font-size: 11px;
  color: var(--text-secondary);
}
</style>
