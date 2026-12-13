<template>
  <button
    type="button"
    class="w-full text-left p-2 rounded-md border transition-colors cursor-pointer"
    :class="rowClass"
    :data-sub-id="sub.id"
    :data-testid="testId"
    :title="`${displayName(sub)} (${shortId}) · ${meta.label}`"
    @click="emit('select', sub.id)"
    @mouseenter="emit('hover', sub.id)"
  >
    <span class="flex items-center gap-1.5 min-w-0">
      <span class="w-1.5 h-1.5 rounded-full shrink-0" :class="[meta.dotClass, meta.status === 'running' ? 'animate-pulse' : '']" />
      <n-tag size="tiny" :type="meta.tagType" :bordered="false">{{ meta.label }}</n-tag>
      <span class="text-xs font-medium truncate flex-1 min-w-0">{{ displayName(sub) }}</span>
      <Check v-if="sub.id === activeSubId" class="w-3.5 h-3.5 text-accent shrink-0" />
      <span class="font-mono text-[10px] text-secondary shrink-0">{{ shortId }}</span>
      <span class="text-[10px] text-secondary shrink-0 whitespace-nowrap">{{ createdText(sub) }}</span>
    </span>
    <span class="flex items-center gap-1.5 mt-1 min-w-0">
      <span class="text-[11px] text-secondary truncate flex-1 min-w-0">{{ taskPreview(sub) }}</span>
      <span class="text-[10px] text-secondary font-mono shrink-0">{{ sub.messageCount ?? 0 }} 条</span>
    </span>
  </button>
</template>
<script setup lang="ts">
import { computed } from 'vue';
import { Check } from 'lucide-vue-next';
import type { SessionMetadata } from '@shared/bridge/hostBridge';
import { getSubSessionShortId, getSubSessionStatusMeta } from '@shared/ui/subSessionStatus';
import { formatRelativeTime, isBadTime } from '@shared/utils/timeFormat';

const props = withDefaults(
  defineProps<{
    /** 子会话行数据（完整 id 透传，短 id 仅展示）。 */
    sub: SessionMetadata;
    /** 当前激活子会话完整 id（空 = 无当前项）。 */
    activeSubId: string;
    /** 行 testid（浮层与右栏各自命名空间）。 */
    testId?: string;
    /** 键盘高亮完整 id（仅浮层使用）。 */
    highlightId?: string;
  }>(),
  { testId: 'sub-session-row', highlightId: '' }
);

const emit = defineEmits<{
  (e: 'select', id: string): void;
  (e: 'hover', id: string): void;
}>();

const meta = computed(() => getSubSessionStatusMeta(props.sub.subStatus));
const shortId = computed(() => getSubSessionShortId(String(props.sub.id)));

const rowClass = computed<string[]>(() => {
  if (props.sub.id === props.activeSubId) return ['bg-elevated', 'border-accent/40'];
  if (props.highlightId && props.sub.id === props.highlightId) return ['border-transparent', 'bg-surface'];
  return ['border-transparent', 'hover:bg-surface'];
});

function displayName(s: SessionMetadata): string {
  return String(s.subLabel || s.title || '').trim() || getSubSessionShortId(String(s.id));
}

function taskPreview(s: SessionMetadata): string {
  const task = String(s.taskPrompt || '').trim();
  if (task) return task;
  return String(s.title || '').trim();
}

function createdText(s: SessionMetadata): string {
  if (isBadTime(s.createdAtUtc)) return '时间未知';
  return formatRelativeTime(s.createdAtUtc);
}
</script>
