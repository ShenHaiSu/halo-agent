<template>
  <div data-testid="sub-session-rail-panel" class="flex flex-col min-h-0">
    <div class="flex items-center justify-between px-1 py-1">
      <span class="text-[11px] text-secondary" data-testid="rail-sub-count"> 共 {{ subs.length }} · 运行中 {{ runningCount }} </span>
    </div>
    <div class="py-8 px-3 text-center text-xs text-secondary" data-testid="rail-sub-empty">当前主会话尚无子代理</div>
  </div>
</template>
<script setup lang="ts">
import { computed } from 'vue';
import { useSubSessionStore } from '@/stores/subSessionStore';
import { getSubSessionStatusMeta } from '@shared/ui/subSessionStatus';

const sub = useSubSessionStore();
const subs = computed(() => sub.subs);
const runningCount = computed(() => subs.value.filter((s) => getSubSessionStatusMeta(s.subStatus).status === 'running').length);
</script>
