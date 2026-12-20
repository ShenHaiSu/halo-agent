<template>
  <div class="space-switcher">
    <n-popover v-model:show="dialogShow" trigger="click">
      <template #trigger>
        <n-button size="small" type="info" :data-testid="`space-switch-current`">
          <component :is="currentMode.icon" class="w-3.5 h-3.5" />
          <span class="switch-label">{{ currentMode.label }}</span>
        </n-button>
      </template>
      <template #default>
        <div class="dialog-cards">
          <div
            v-for="m in allModes"
            :key="m.kind"
            :class="['mode-card', { disabled: m.disabled }]"
            :data-testid="`space-dialog-card-${m.kind}`"
            @click.self="pickMode(m)"
          >
            <component :is="m.icon" class="mode-icon" :class="{ disabled: m.disabled }" />
            <div class="mode-title" :class="{ disabled: m.disabled }">{{ m.label }}</div>
            <div class="mode-desc" :class="{ disabled: m.disabled }">{{ modeDesc(m.kind) }}</div>
            <span class="mode-badge" :class="{ disabled: m.disabled }">
              {{ m.disabled ? '等待开发' : '可用' }}
            </span>
          </div>
        </div>
      </template>
    </n-popover>
  </div>
</template>

<script setup lang="ts">
import { ref, computed } from 'vue';
import { SPACE_MODES, type SpaceKind } from './spaceMode';

const props = defineProps<{ current: SpaceKind }>();
const emit = defineEmits<{ (e: 'switch', kind: SpaceKind): void }>();

const dialogShow = ref(false);

const currentMode = computed(() => SPACE_MODES.find((m) => m.kind === props.current)!);
const allModes = computed(() => [...SPACE_MODES]);

const MODE_DESC: Record<SpaceKind, string> = {
  workbench: '智能体对话与工具链',
  roleplay: '角色扮演与沉浸式会话',
  serverCtrl: '服务器控制面板',
  multimedia: '多媒体资源管理',
};

function modeDesc(kind: SpaceKind): string {
  return MODE_DESC[kind];
}

function pickMode(m: (typeof SPACE_MODES)[number]): void {
  if (m.disabled) return;
  dialogShow.value = false;
  emit('switch', m.kind);
}
</script>

<style scoped>
.space-switcher {
  display: flex;
  flex-direction: column;
  gap: 4px;
}
.dialog-cards {
  display: grid;
  grid-template-columns: repeat(2, 1fr);
  gap: 12px;
  min-width: 320px;
  padding: 8px 0;
  box-sizing: border-box;
}
.mode-card {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding: 16px 12px;
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  background: var(--bg-surface);
  cursor: pointer;
  transition:
    border-color 0.2s,
    background-color 0.2s;
}
.mode-card:hover:not(.disabled) {
  border-color: var(--accent-primary);
}
.mode-card.disabled {
  opacity: 0.6;
  filter: grayscale(1);
  cursor: not-allowed;
}
.mode-icon {
  width: 32px;
  height: 32px;
  color: var(--text-primary);
}
.mode-card.disabled .mode-icon {
  color: var(--text-secondary);
}
.mode-title {
  font-size: 14px;
  font-weight: 600;
  color: var(--text-primary);
  overflow-wrap: anywhere;
}
.mode-card.disabled .mode-title {
  color: var(--text-secondary);
}
.mode-desc {
  font-size: 11px;
  color: var(--text-secondary);
  text-align: center;
  overflow-wrap: anywhere;
}
.mode-badge {
  font-size: 10px;
  padding: 2px 6px;
  border-radius: 10px;
  margin-top: auto;
  white-space: nowrap;
}
.mode-card:not(.disabled) .mode-badge {
  background: var(--color-success);
  color: #ffffff;
}
.mode-card.disabled .mode-badge {
  background: var(--border-subtle);
  color: var(--text-secondary);
}
</style>
