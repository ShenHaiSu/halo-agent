<template>
  <div class="pm-list">
    <n-card v-for="p in plugins" :key="p.id" size="small" class="pm-item" :data-testid="`pm-item-${p.id}`">
      <template #header>
        <div class="pm-item-head">
          <Puzzle class="w-4 h-4 text-blue-400 pm-icon" />
          <span class="pm-name">{{ p.name }}</span>
          <n-tag size="small" type="info" round>{{ p.version }}</n-tag>
          <n-tag size="small" :type="statusTagType(p.status)" round :bordered="false" :data-testid="`pm-status-${p.id}`">
            {{ statusLabel(p.status) }}
          </n-tag>
          <n-tag v-for="c in p.capabilityKinds" :key="c" size="small" round :bordered="false" class="pm-cap-tag">
            {{ capabilityLabel(c) }}
          </n-tag>
          <n-tag v-if="p.status === 'error'" size="small" type="error" round :bordered="false">需处理</n-tag>
        </div>
      </template>
      <template #header-extra>
        <n-switch
          :value="p.enabled"
          :disabled="p.status === 'error'"
          size="small"
          :data-testid="`pm-toggle-${p.id}`"
          @update:value="(v: boolean) => emit('toggle', p, v)"
        />
      </template>
      <div class="pm-meta text-secondary">
        <span class="pm-id">id: {{ p.id }}</span>
        <span v-if="p.description" class="pm-desc">{{ p.description }}</span>
      </div>
      <div v-if="p.errorMessage" class="pm-err text-xs" :data-testid="`pm-error-${p.id}`">{{ p.errorMessage }}</div>
      <div class="pm-perms">
        <n-tag v-for="perm in p.permissions" :key="perm" size="small" round :bordered="false" type="warning" class="pm-perm-tag">
          {{ permissionLabel(perm) }}
        </n-tag>
      </div>
      <template #footer>
        <div class="pm-footer-actions">
          <n-button size="small" quaternary :data-testid="`pm-detail-${p.id}`" @click="emit('detail', p)">详情</n-button>
          <n-button size="small" quaternary :data-testid="`pm-log-${p.id}`" @click="emit('log', p)">日志</n-button>
          <n-button size="small" quaternary type="error" :data-testid="`pm-uninstall-${p.id}`" @click="emit('uninstall', p)">
            卸载
          </n-button>
        </div>
      </template>
    </n-card>
  </div>
</template>

<script setup lang="ts">
import { Puzzle } from 'lucide-vue-next';
import { PLUGIN_STATUS_LABELS, PLUGIN_PERMISSION_LABELS, type PluginListItem, type PluginStatus } from '@shared/bridge/hostBridge';

defineProps<{ plugins: PluginListItem[] }>();

const emit = defineEmits<{
  toggle: [plugin: PluginListItem, enabled: boolean];
  detail: [plugin: PluginListItem];
  uninstall: [plugin: PluginListItem];
  log: [plugin: PluginListItem];
}>();

function statusLabel(s: PluginStatus): string {
  return PLUGIN_STATUS_LABELS[s] ?? s;
}

function statusTagType(s: PluginStatus): 'success' | 'default' | 'error' | 'warning' | 'info' {
  if (s === 'enabled') return 'success';
  if (s === 'error') return 'error';
  if (s === 'disabled') return 'default';
  return 'info';
}

function capabilityLabel(c: string): string {
  const map: Record<string, string> = { tools: '工具', bridgeMethods: '桥方法', ui: '界面' };
  return map[c] ?? c;
}

function permissionLabel(p: string): string {
  return PLUGIN_PERMISSION_LABELS[p] ?? p;
}
</script>

<style scoped>
.pm-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.pm-item-head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.pm-icon {
  flex-shrink: 0;
}
.pm-name {
  font-weight: 600;
}
.pm-cap-tag,
.pm-perm-tag {
  font-size: 11px;
}
.pm-meta {
  display: flex;
  flex-direction: column;
  gap: 2px;
  font-size: 12px;
}
.pm-id {
  font-family: monospace;
}
.pm-err {
  color: #e88045;
  word-break: break-all;
}
.pm-perms {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  margin-top: 6px;
}
.pm-footer-actions {
  display: flex;
  gap: 6px;
}
</style>
