<template>
  <div class="event-config" data-testid="event-config-panel">
    <div class="panel-head">
      <h3 class="panel-title">事件时间线</h3>
      <span v-if="confirmed" class="confirmed-mark" data-testid="event-confirmed">
        <CircleCheck class="confirmed-icon" :size="14" />
        已完成
      </span>
    </div>

    <div class="panel-body">
      <ol v-if="sortedEvents.length" class="timeline" data-testid="event-timeline">
        <li v-for="event in sortedEvents" :key="event.id" class="timeline-item" :class="{ 'is-important': event.important }">
          <span class="timeline-dot" aria-hidden="true" />
          <div class="timeline-content">
            <span class="event-text">{{ event.text }}</span>
            <span v-if="event.important" class="important-tag">重要</span>
          </div>
        </li>
      </ol>
      <div v-else class="empty-state" data-testid="event-empty">
        <span class="empty-title">暂无事件</span>
        <span class="empty-desc">事件可为空；用下方输入框记一笔，或点击「完成」显式确认。</span>
      </div>
    </div>

    <div class="panel-foot">
      <div class="composer-row">
        <input
          v-model="draft"
          class="event-input"
          type="text"
          placeholder="记一笔（本地体验态，未持久化）"
          data-testid="event-draft-input"
          @keyup.enter="appendEvent"
        />
        <label class="important-toggle">
          <input v-model="markImportant" type="checkbox" data-testid="event-important-toggle" />
          <span>重要</span>
        </label>
        <button type="button" class="add-btn" data-testid="event-add" @click="appendEvent">记</button>
      </div>
      <button v-if="!confirmed" type="button" class="complete-btn" data-testid="event-confirm" @click="store.confirmEvent()">完成</button>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue';
import { CircleCheck } from 'lucide-vue-next';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';

interface TimelineEvent {
  id: number;
  text: string;
  important: boolean;
}

const store = useSpaceConfigStore();

const draft = ref('');
const markImportant = ref(false);
const localEvents = ref<TimelineEvent[]>([]);
let nextId = 1;

const confirmed = computed(() => store.config?.eventConfirmed ?? false);
// 重要事件置顶，其余按录入顺序；体验态数据仅存活于本组件。
const sortedEvents = computed(() => [...localEvents.value].sort((a, b) => Number(b.important) - Number(a.important) || a.id - b.id));

function appendEvent(): void {
  const text = draft.value.trim();
  if (!text) return;
  localEvents.value.push({ id: nextId, text, important: markImportant.value });
  nextId += 1;
  draft.value = '';
  markImportant.value = false;
}
</script>

<style scoped>
.event-config,
.panel-body {
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
}
.event-config {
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
.confirmed-mark {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11px;
  color: var(--color-success);
  white-space: nowrap;
}
.confirmed-icon {
  color: var(--color-success);
}
.panel-body {
  flex: 1 1 auto;
  overflow: auto;
  padding-top: 10px;
}
.timeline {
  display: flex;
  flex-direction: column;
  gap: 0;
  margin: 0;
  padding: 0 0 0 4px;
  list-style: none;
}
.timeline-item {
  position: relative;
  display: flex;
  gap: 10px;
  min-width: 0;
  padding: 6px 0 6px 12px;
  border-left: 2px solid var(--border-subtle);
}
.timeline-item.is-important {
  border-left-color: var(--accent-primary);
}
.timeline-dot {
  position: absolute;
  left: -5px;
  top: 11px;
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: var(--text-secondary);
}
.timeline-item.is-important .timeline-dot {
  background: var(--accent-primary);
}
.timeline-content {
  display: flex;
  align-items: flex-start;
  flex-wrap: wrap;
  gap: 6px;
  min-width: 0;
}
.event-text {
  min-width: 0;
  font-size: 12px;
  color: var(--text-primary);
  overflow-wrap: anywhere;
  word-break: break-word;
}
.important-tag {
  flex: 0 0 auto;
  padding: 0 5px;
  border-radius: 8px;
  font-size: 10px;
  color: var(--accent-primary);
  border: 1px solid var(--accent-primary);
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
  display: flex;
  flex-direction: column;
  gap: 8px;
  flex: 0 0 auto;
  padding-top: 8px;
  border-top: 1px solid var(--border-subtle);
}
.composer-row {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.event-input {
  flex: 1 1 auto;
  min-width: 0;
  box-sizing: border-box;
  padding: 5px 7px;
  border: 1px solid var(--border-subtle);
  border-radius: 5px;
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12px;
}
.important-toggle {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  flex: 0 0 auto;
  font-size: 11px;
  color: var(--text-secondary);
}
.add-btn,
.complete-btn {
  flex: 0 0 auto;
  padding: 5px 10px;
  border: 1px solid var(--accent-primary);
  border-radius: 5px;
  background: var(--bg-surface);
  color: var(--accent-primary);
  font-size: 12px;
  cursor: pointer;
}
.complete-btn {
  width: 100%;
}
</style>
