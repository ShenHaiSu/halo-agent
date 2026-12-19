<template>
  <div class="config-status" data-testid="space-config-status" :data-state="state ?? 'idle'">
    <span class="config-status-dot" :class="`is-${state ?? 'idle'}`" data-testid="space-config-status-dot" aria-hidden="true" />
    <span class="config-status-label" data-testid="space-config-status-label">{{ statusLabel }}</span>
  </div>
</template>

<script lang="ts">
import type { Component } from 'vue';
import { IdCard, BookOpen, ScrollText } from 'lucide-vue-next';

/** 角色扮演右栏专用页签标识。 */
export type SidebarTabKey = 'roleplay-card' | 'roleplay-worldbook' | 'roleplay-event';

/** 右栏页签定义：图标统一为矢量组件，禁用字符图标。 */
export interface SidebarTabDefinition {
  key: SidebarTabKey;
  label: string;
  icon: Component;
  badge: string;
}

/** 右栏页签顺序固定为卡、书、事；badge 由外壳按未完成分区填充。 */
export const SPACE_SIDEBAR_TABS: SidebarTabDefinition[] = [
  { key: 'roleplay-card', label: '角色卡', icon: IdCard, badge: '' },
  { key: 'roleplay-worldbook', label: '世界书', icon: BookOpen, badge: '' },
  { key: 'roleplay-event', label: '事件', icon: ScrollText, badge: '' },
];
</script>

<script setup lang="ts">
import { computed } from 'vue';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import { deriveConfigState, type ConfigState } from '@features/roleplay/model/spaceConfig';

const store = useSpaceConfigStore();

const state = computed<ConfigState | null>(() => (store.config ? deriveConfigState(store.config) : null));

const STATUS_LABELS: Record<ConfigState, string> = {
  unconfigured: '未配置',
  configuring: '配置中',
  ready: '已就绪',
  locked: '已锁定',
};
const statusLabel = computed(() => (state.value ? STATUS_LABELS[state.value] : '未加载'));
</script>

<style scoped>
.config-status {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.config-status-dot {
  flex: 0 0 8px;
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--border-subtle);
}
.config-status-dot.is-unconfigured {
  background: var(--text-secondary);
}
.config-status-dot.is-configuring {
  background: var(--accent-primary);
}
.config-status-dot.is-ready {
  background: var(--color-success);
}
.config-status-dot.is-locked {
  background: var(--color-error);
}
.config-status-label {
  font-size: 11px;
  color: var(--text-secondary);
  white-space: nowrap;
}
</style>
