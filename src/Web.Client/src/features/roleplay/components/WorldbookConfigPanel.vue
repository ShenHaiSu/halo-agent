<template>
  <div class="worldbook-config" data-testid="worldbook-config-panel">
    <div class="panel-head">
      <h3 class="panel-title">世界书</h3>
      <span class="source-badge" :data-source="worldbookSource" data-testid="worldbook-source">{{ sourceLabel }}</span>
    </div>

    <div class="panel-body">
      <div class="counter-bar" data-testid="worldbook-counter">
        <span
          >本轮命中 <b>{{ hitCount }}</b> 条</span
        >
        <span
          >裁剪 <b>{{ trimCount }}</b> 条</span
        >
      </div>

      <section class="entries-block">
        <div v-if="entries.length" class="entry-list" data-testid="worldbook-entries">
          <div v-for="entry in entries" :key="entry.id" class="entry-row">
            <span class="entry-key">{{ entry.key }}</span>
            <span class="entry-value">{{ entry.content }}</span>
          </div>
        </div>
        <div v-else class="empty-state" data-testid="worldbook-empty">
          <span class="empty-title">当前无逐条世界书数据</span>
          <span class="empty-desc">条目由宿主下发；可确认继承卡自带世界书，或显式选择不使用。</span>
        </div>
      </section>
    </div>

    <div class="panel-foot">
      <div v-if="confirmed" class="confirmed-mark" data-testid="worldbook-confirmed">
        <CircleCheck class="confirmed-icon" :size="15" />
        <span>已确认 · {{ sourceLabel }}</span>
      </div>
      <div v-else class="confirm-actions">
        <button type="button" class="confirm-btn" data-testid="worldbook-confirm-inherited" @click="store.confirmWorldbook('inherited')">
          继承
        </button>
        <button type="button" class="confirm-btn" data-testid="worldbook-confirm-none" @click="store.confirmWorldbook('none')">
          不使用
        </button>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import { CircleCheck } from 'lucide-vue-next';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import type { SpaceConfigSnapshot } from '@features/roleplay/model/spaceConfig';

type WorldbookSource = SpaceConfigSnapshot['worldbookSource'];

interface WorldbookEntry {
  id: string;
  key: string;
  content: string;
}

const store = useSpaceConfigStore();

const SOURCE_LABELS: Record<WorldbookSource, string> = {
  inherited: '继承快照',
  model: '模型写入',
  manual: '手动',
  none: '不使用',
};

const worldbookSource = computed<WorldbookSource>(() => store.config?.worldbookSource ?? 'none');
const sourceLabel = computed(() => SOURCE_LABELS[worldbookSource.value]);
const confirmed = computed(() => store.config?.worldbookConfirmed ?? false);
const hitCount = computed(() => store.config?.hitCount ?? 0);
const trimCount = computed(() => store.config?.trimCount ?? 0);

// 配置快照未携带逐条世界书；宿主下发前保持空态，避免展示臆造条目。
const entries = computed<WorldbookEntry[]>(() => []);
</script>

<style scoped>
.worldbook-config,
.panel-body {
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
}
.worldbook-config {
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
.source-badge {
  flex: 0 0 auto;
  padding: 1px 6px;
  border: 1px solid var(--border-subtle);
  border-radius: 10px;
  font-size: 11px;
  color: var(--text-secondary);
  white-space: nowrap;
}
.source-badge[data-source='inherited'],
.source-badge[data-source='model'],
.source-badge[data-source='manual'] {
  border-color: var(--accent-primary);
  color: var(--accent-primary);
}
.panel-body {
  flex: 1 1 auto;
  overflow: auto;
  gap: 10px;
  padding-top: 10px;
}
.counter-bar {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  flex: 0 0 auto;
  font-size: 11px;
  color: var(--text-secondary);
}
.counter-bar b {
  color: var(--text-primary);
  font-weight: 600;
}
.entries-block {
  min-width: 0;
}
.entry-list {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 6px 8px;
  border: 1px solid var(--border-subtle);
  border-radius: 6px;
  background: var(--bg-surface);
}
.entry-row {
  display: flex;
  gap: 8px;
  min-width: 0;
  font-size: 12px;
}
.entry-key {
  flex: 0 0 auto;
  color: var(--accent-primary);
}
.entry-value {
  min-width: 0;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}
.empty-state {
  display: flex;
  flex-direction: column;
  gap: 4px;
  padding: 14px 10px;
  border: 1px dashed var(--border-subtle);
  border-radius: 6px;
}
.empty-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-primary);
}
.empty-desc {
  font-size: 11px;
  color: var(--text-secondary);
  overflow-wrap: anywhere;
}
.panel-foot {
  flex: 0 0 auto;
  padding-top: 8px;
  border-top: 1px solid var(--border-subtle);
}
.confirm-actions {
  display: flex;
  gap: 8px;
}
.confirm-btn {
  flex: 1 1 0;
  padding: 6px 8px;
  border: 1px solid var(--accent-primary);
  border-radius: 5px;
  background: var(--bg-surface);
  color: var(--accent-primary);
  font-size: 12px;
  cursor: pointer;
}
.confirmed-mark {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--color-success);
}
.confirmed-icon {
  color: var(--color-success);
}
</style>
