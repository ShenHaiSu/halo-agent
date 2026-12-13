<template>
  <div data-testid="sub-session-rail-panel" class="flex flex-col min-h-0">
    <div class="flex items-center justify-between px-1 py-1">
      <span class="text-[11px] text-secondary" data-testid="rail-sub-count"> 共 {{ filtered.length }} · 运行中 {{ runningCount }} </span>
      <n-button size="tiny" quaternary data-testid="rail-sub-refresh" @click="onRefresh">刷新</n-button>
    </div>
    <n-input v-model:value="searchText" clearable size="small" placeholder="搜索标签 / 任务 / id / 状态" data-testid="rail-sub-search">
      <template #prefix>
        <Search class="w-3.5 h-3.5 text-secondary" />
      </template>
    </n-input>
    <div class="mt-2 space-y-1" data-testid="rail-sub-list">
      <div v-if="subs.length === 0" class="py-8 text-center text-xs text-secondary" data-testid="rail-sub-empty">当前主会话尚无子代理</div>
      <div v-else-if="filtered.length === 0" class="py-8 text-center text-xs text-secondary space-y-2" data-testid="rail-sub-no-match">
        <div>没有匹配「{{ searchText.trim() }}」的子代理</div>
        <n-button size="tiny" data-testid="rail-sub-clear-search" @click="clearSearch">清空搜索</n-button>
      </div>
      <SubSessionRow
        v-for="s in filtered"
        :key="s.id"
        :sub="s"
        :active-sub-id="sub.activeSubId"
        :test-id="`rail-sub-row-${s.id}`"
        @select="pickSub"
      />
    </div>
  </div>
</template>
<script setup lang="ts">
import { computed, ref } from 'vue';
import { Search } from 'lucide-vue-next';
import { useSubSessionStore } from '@/stores/subSessionStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { filterSubSessions, getSubSessionStatusMeta, sortSubSessionsNewestFirst } from '@shared/ui/subSessionStatus';
import SubSessionRow from './SubSessionRow.vue';

const sub = useSubSessionStore();
const ws = useWorkspaceStore();
const searchText = ref('');

const subs = computed(() => sub.subs);
/** 后端已按创建时间倒序，此处仅同口径兜底复核（乱序输入恢复倒序），不重定义排序口径。 */
const orderedSubs = computed(() => sortSubSessionsNewestFirst(subs.value));
const filtered = computed(() => filterSubSessions(orderedSubs.value, searchText.value));
const runningCount = computed(() => orderedSubs.value.filter((s) => getSubSessionStatusMeta(s.subStatus).status === 'running').length);

function resolveParent(): { wsId: string; parentId: string } {
  const wsId = ws.activeWorkspaceId || '';
  const parentId = sub.mode === 'sub' ? sub.parentId || '' : ws.activeSessionId || '';
  return { wsId, parentId };
}

function onRefresh(): void {
  const { wsId, parentId } = resolveParent();
  if (wsId && parentId) void sub.refreshList(wsId, parentId);
}

function pickSub(id: string): void {
  if (!id) return;
  if (id === sub.activeSubId) return;
  const { wsId, parentId } = resolveParent();
  if (!wsId || !parentId) {
    console.warn('[sub-session] rail pick skipped: missing workspace or parent session');
    return;
  }
  void sub.enterSub(wsId, parentId, id);
}

function clearSearch(): void {
  searchText.value = '';
}
</script>
