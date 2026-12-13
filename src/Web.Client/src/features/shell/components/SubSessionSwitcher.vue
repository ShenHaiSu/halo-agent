<template>
  <n-popover
    v-model:show="panelOpen"
    trigger="click"
    placement="bottom-start"
    :style="{ width: '380px', padding: '0' }"
    data-testid="topbar-sub-dropdown"
    @update:show="onPanelShowChange"
  >
    <template #trigger>
      <span
        ref="triggerRef"
        data-testid="topbar-sub-crumb"
        class="truncate max-w-[260px] cursor-pointer text-accent"
        tabindex="0"
        :title="triggerTitle"
        @keydown.enter.prevent="panelOpen = true"
        @keydown.space.prevent="panelOpen = true"
        >{{ triggerText }} ▾</span
      >
    </template>

    <div class="flex flex-col" style="max-height: min(70vh, 560px)">
      <div class="shrink-0 px-3 pt-3 pb-2 border-b border-subtle space-y-2">
        <div class="flex items-center justify-between">
          <span class="text-xs font-semibold text-primary">子代理会话</span>
          <span class="text-[11px] text-secondary" data-testid="sub-switcher-count">
            共 {{ filtered.length }} · 运行中 {{ runningCount }}
          </span>
        </div>
        <n-input
          ref="searchInputRef"
          v-model:value="searchText"
          clearable
          size="small"
          placeholder="搜索标签 / 任务 / id / 状态"
          data-testid="sub-switcher-search"
          @keydown="onSearchKeydown"
          @update:value="onSearchInput"
        >
          <template #prefix>
            <Search class="w-3.5 h-3.5 text-secondary" />
          </template>
        </n-input>
      </div>

      <div
        ref="listScrollRef"
        class="flex-1 min-h-0 overflow-y-auto p-2 space-y-1"
        data-testid="sub-switcher-list"
        @keydown="onListKeydown"
      >
        <div v-if="props.subs.length === 0" class="py-8 text-center text-xs text-secondary" data-testid="sub-switcher-empty">
          暂无子代理会话
        </div>
        <div
          v-else-if="filtered.length === 0"
          class="py-8 text-center text-xs text-secondary space-y-2"
          data-testid="sub-switcher-no-match"
        >
          <div>没有匹配「{{ searchText.trim() }}」的子代理</div>
          <n-button size="tiny" data-testid="sub-switcher-clear-search" @click="clearSearch">清空搜索</n-button>
        </div>
        <button
          v-for="sub in filtered"
          :key="sub.id"
          type="button"
          :data-sub-id="sub.id"
          data-testid="sub-switcher-row"
          class="w-full text-left p-2 rounded-md border transition-colors cursor-pointer"
          :class="rowClass(sub.id)"
          :title="`${displayName(sub)} (${String(sub.id).slice(-6)}) · ${metaOf(sub).label}`"
          @click="pickSub(sub.id)"
          @mouseenter="highlightId = sub.id"
        >
          <span class="flex items-center gap-1.5 min-w-0">
            <span
              class="w-1.5 h-1.5 rounded-full shrink-0"
              :class="[metaOf(sub).dotClass, metaOf(sub).status === 'running' ? 'animate-pulse' : '']"
            />
            <n-tag size="tiny" :type="metaOf(sub).tagType" :bordered="false">{{ metaOf(sub).label }}</n-tag>
            <span class="text-xs font-medium truncate flex-1 min-w-0">{{ displayName(sub) }}</span>
            <Check v-if="sub.id === props.activeSubId" class="w-3.5 h-3.5 text-accent shrink-0" />
            <span class="font-mono text-[10px] text-secondary shrink-0">{{ String(sub.id).slice(-6) }}</span>
            <span class="text-[10px] text-secondary shrink-0 whitespace-nowrap">{{ createdText(sub) }}</span>
          </span>
          <span class="flex items-center gap-1.5 mt-1 min-w-0">
            <span class="text-[11px] text-secondary truncate flex-1 min-w-0">{{ taskPreview(sub) }}</span>
            <span class="text-[10px] text-secondary font-mono shrink-0">{{ sub.messageCount ?? 0 }} 条</span>
          </span>
        </button>
      </div>

      <div class="shrink-0 px-3 py-1.5 border-t border-subtle text-[10px] text-secondary">↑↓ 选择 · Enter 打开 · Esc 关闭</div>
    </div>
  </n-popover>
</template>

<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import { Check, Search } from 'lucide-vue-next';
import type { SessionMetadata } from '@shared/bridge/hostBridge';
import { filterSubSessions, getSubSessionShortId, getSubSessionStatusMeta, sortSubSessionsNewestFirst } from '@shared/ui/subSessionStatus';
import { formatRelativeTime, isBadTime } from '@shared/utils/timeFormat';

interface SubSessionSwitcherProps {
  /** 子会话列表（后端已按创建时间倒序；组件仅做同口径兜底排序与搜索过滤）。 */
  subs: SessionMetadata[];
  /** 当前激活子会话完整 id（空 = 无当前项）。 */
  activeSubId: string;
  /** 触发器主标签（父组件已算好的短标签；空时组件回退到当前项标签）。 */
  triggerLabel?: string;
}

const props = withDefaults(defineProps<SubSessionSwitcherProps>(), {
  triggerLabel: '',
});

const emit = defineEmits<{
  /** 选中完整 id（同 id 由父组件短路：仅关面板不重刷，或组件层直接关面板不 emit）。 */
  (e: 'select', id: string): void;
  /** 面板打开意图（供父组件后台刷新一次列表，不阻塞开面板）。 */
  (e: 'open'): void;
}>();

const panelOpen = ref(false);
const searchText = ref('');
const highlightId = ref('');
const triggerRef = ref<HTMLElement | null>(null);
const searchInputRef = ref<{ focus: () => void } | null>(null);
const listScrollRef = ref<HTMLElement | null>(null);

/**
 * 显示序：信任后端倒序，仅在后端未翻转的老缓存下兜底——
 * 先按同口径倒序比较确认入参已倒序时保持原样；乱序输入则按倒序重排展示（口径单源仍在后端，此处只做显示复核）。
 */
const orderedSubs = computed<SessionMetadata[]>(() => {
  const list = props.subs;
  for (let i = 1; i < list.length; i += 1) {
    const a = list[i - 1];
    const b = list[i];
    // 用同口径比较器校验相邻序：a 应不晚于 b（倒序语义下 a 的位置 <= b）；乱序则触发兜底重排。
    const isDesc =
      !isBadTime(a.createdAtUtc) && !isBadTime(b.createdAtUtc) && new Date(a.createdAtUtc).getTime() < new Date(b.createdAtUtc).getTime();
    const sameOk =
      isBadTime(a.createdAtUtc) === isBadTime(b.createdAtUtc) && a.createdAtUtc === b.createdAtUtc ? String(a.id) >= String(b.id) : true;
    if (isDesc || !sameOk) return sortSubSessionsNewestFirst(list);
  }
  return list;
});

const filtered = computed(() => filterSubSessions(orderedSubs.value, searchText.value));

const runningCount = computed(() => orderedSubs.value.filter((s) => getSubSessionStatusMeta(s.subStatus).status === 'running').length);

const activeSub = computed(() => orderedSubs.value.find((s) => s.id === props.activeSubId));

const triggerTitle = computed(() => {
  const label = props.triggerLabel || activeSub.value?.subLabel || activeSub.value?.title || '';
  const shortId = getSubSessionShortId(props.activeSubId);
  return shortId ? `${label} (${shortId})` : label;
});

const triggerText = computed(() => {
  const label = props.triggerLabel || activeSub.value?.subLabel || activeSub.value?.title || '';
  const shortId = getSubSessionShortId(props.activeSubId);
  return shortId ? `${label}(${shortId})` : label;
});

function metaOf(sub: SessionMetadata) {
  return getSubSessionStatusMeta(sub.subStatus);
}

function displayName(sub: SessionMetadata): string {
  return String(sub.subLabel || sub.title || '').trim() || getSubSessionShortId(String(sub.id));
}

function taskPreview(sub: SessionMetadata): string {
  const task = String(sub.taskPrompt || '').trim();
  if (task) return task;
  return String(sub.title || '').trim();
}

function createdText(sub: SessionMetadata): string {
  if (isBadTime(sub.createdAtUtc)) return '时间未知';
  return formatRelativeTime(sub.createdAtUtc);
}

function rowClass(id: string): string[] {
  if (id === props.activeSubId) return ['bg-elevated', 'border-accent/40'];
  if (id === highlightId.value) return ['border-transparent', 'bg-surface'];
  return ['border-transparent', 'hover:bg-surface'];
}

function focusSearch(): void {
  nextTick(() => {
    try {
      searchInputRef.value?.focus();
    } catch {
      /* jsdom 无布局时聚焦可能抛错，静默 */
    }
  });
}

function scrollHighlightIntoView(): void {
  nextTick(() => {
    const root = listScrollRef.value;
    if (!root || !highlightId.value) return;
    const el = root.querySelector<HTMLElement>(`[data-sub-id="${CSS.escape(highlightId.value)}"]`);
    el?.scrollIntoView?.({ block: 'nearest' });
  });
}

function resetFiltersAndHighlight(): void {
  searchText.value = '';
  const list = filtered.value;
  const wanted = list.find((s) => s.id === props.activeSubId)?.id || list[0]?.id || '';
  highlightId.value = wanted;
}

function onPanelShowChange(show: boolean): void {
  panelOpen.value = show;
  if (show) {
    emit('open');
    resetFiltersAndHighlight();
    focusSearch();
    scrollHighlightIntoView();
  }
}

function onSearchInput(): void {
  nextTick(() => {
    const list = filtered.value;
    if (!list.length) {
      highlightId.value = '';
      return;
    }
    if (!list.some((s) => s.id === highlightId.value)) {
      highlightId.value = list.find((s) => s.id === props.activeSubId)?.id || list[0].id;
    }
    scrollHighlightIntoView();
  });
}

function clearSearch(): void {
  searchText.value = '';
  onSearchInput();
  focusSearch();
}

function moveHighlight(delta: 1 | -1): void {
  const list = filtered.value;
  if (!list.length) return;
  const idx = list.findIndex((s) => s.id === highlightId.value);
  const nextIdx = idx < 0 ? 0 : Math.min(list.length - 1, Math.max(0, idx + delta));
  highlightId.value = list[nextIdx].id;
  scrollHighlightIntoView();
}

function pickSub(id: string): void {
  if (!id) return;
  panelOpen.value = false;
  if (id === props.activeSubId) return;
  emit('select', id);
}

function confirmHighlight(): void {
  if (highlightId.value) pickSub(highlightId.value);
}

function closePanel(): void {
  panelOpen.value = false;
  nextTick(() => {
    try {
      triggerRef.value?.focus();
    } catch {
      /* 静默 */
    }
  });
}

function onSearchKeydown(event: KeyboardEvent): void {
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    event.preventDefault();
    moveHighlight(event.key === 'ArrowDown' ? 1 : -1);
  } else if (event.key === 'Enter') {
    event.preventDefault();
    confirmHighlight();
  } else if (event.key === 'Escape') {
    event.preventDefault();
    closePanel();
  }
}

function onListKeydown(event: KeyboardEvent): void {
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    event.preventDefault();
    moveHighlight(event.key === 'ArrowDown' ? 1 : -1);
  } else if (event.key === 'Enter') {
    event.preventDefault();
    confirmHighlight();
  } else if (event.key === 'Escape') {
    event.preventDefault();
    closePanel();
  }
}

watch(
  () => props.activeSubId,
  () => {
    if (!panelOpen.value) return;
    resetFiltersAndHighlight();
    scrollHighlightIntoView();
  }
);
</script>
