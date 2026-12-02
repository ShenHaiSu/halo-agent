<template>
  <n-empty v-if="!rows.length" description="暂无拒绝记录" />
  <n-list v-else size="small" :show-divider="false">
    <n-list-item v-for="(r, i) in rows" :key="`${r.code}-${r.callId}-${i}`" data-testid="agent-rejection-row">
      <n-text depth="3" class="font-mono" style="font-size: 11px; overflow-wrap: anywhere">
        [{{ r.code }}] {{ r.callId }} · {{ formatRejectionTime(r.atUtc) }}
      </n-text>
    </n-list-item>
  </n-list>
</template>
<script setup lang="ts">
import { formatRejectionTime } from '../utils/agentBehaviorFormat';

defineProps<{ rows: Array<{ code: string; callId: string; atUtc: string }> }>();
</script>
