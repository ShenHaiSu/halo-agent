<template>
  <n-card title="用量库状态" size="small">
    <div class="space-y-3">
      <n-alert v-if="usageRes && !usageRes.ok" type="warning" :show-icon="false" data-testid="usage-db-unsupported">
        当前通道不支持用量库状态查询
      </n-alert>
      <n-descriptions v-else bordered :column="1" size="small" label-placement="top" data-testid="usage-db-status">
        <n-descriptions-item label="数据库路径">
          <span class="font-mono text-xs break-all">{{ usageRes?.data?.dbPath || '加载中...' }}</span>
        </n-descriptions-item>
        <n-descriptions-item label="记录数">{{ usageRes?.data?.recordCount ?? 0 }}</n-descriptions-item>
        <n-descriptions-item label="数据库大小">{{ formatBytes(usageRes?.data?.dbSizeBytes ?? 0) }}</n-descriptions-item>
        <n-descriptions-item label="最早 / 最近日期">
          {{ usageRes?.data?.oldestDate || '-' }} ~ {{ usageRes?.data?.newestDate || '-' }}
        </n-descriptions-item>
      </n-descriptions>
    </div>
  </n-card>
</template>

<script setup lang="ts">
import { ref, onMounted } from 'vue';
import { useSystemStore } from '@/stores/systemStore';
import { formatSmartBytesShort } from '@shared/utils/formatSmartBytes';
import type { BridgeResponse, UsageDbStatus } from '@shared/bridge/hostBridge';

const systemStore = useSystemStore();
const usageRes = ref<BridgeResponse<UsageDbStatus> | null>(null);

function formatBytes(bytes: number): string {
  return formatSmartBytesShort(bytes);
}

onMounted(async () => {
  try {
    usageRes.value = await systemStore.getUsageDbStatus();
  } catch (e) {
    usageRes.value = { ok: false, message: e instanceof Error ? e.message : String(e) };
  }
});
</script>
