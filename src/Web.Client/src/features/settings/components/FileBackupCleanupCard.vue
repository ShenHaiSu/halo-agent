<template>
  <n-card title="文件备份清理" size="small" data-testid="file-backup-cleanup-card">
    <div class="space-y-3">
      <div class="text-[11px] text-secondary font-mono">当前：{{ scannedText }} · 配额 500 MB</div>

      <div class="flex items-center gap-2 flex-wrap">
        <n-select v-model:value="scope" :options="scopeOptions" size="small" class="w-40" data-testid="file-backup-scope-select" />
        <n-input-number
          v-model:value="retentionDays"
          :min="1"
          :max="3650"
          size="small"
          class="w-28"
          data-testid="file-backup-retention-input"
        />
        <span class="text-[11px] text-secondary">天</span>
        <n-button
          size="small"
          secondary
          :loading="sampling"
          :disabled="!canCleanup || sampling || cleaning"
          data-testid="file-backup-sample-btn"
          @click="handleSample"
        >
          <template #icon>
            <Brush class="w-3.5 h-3.5" />
          </template>
          统计（不删除）
        </n-button>
        <n-button
          size="small"
          type="error"
          ghost
          :loading="cleaning"
          :disabled="!canCleanup || sampling || cleaning || !report"
          data-testid="file-backup-purge-btn"
          @click="handlePurgeClick"
        >
          <template #icon>
            <Trash2 class="w-3.5 h-3.5" />
          </template>
          清理…
        </n-button>
      </div>

      <div v-if="!canCleanup" class="text-[11px] text-secondary" data-testid="file-backup-unsupported-tip">
        当前宿主不支持文件备份清理，请升级后重试
      </div>

      <div v-if="report" class="setting-inset p-2.5 text-[11px] space-y-1 font-mono" data-testid="file-backup-report">
        <div>扫描 {{ report.scannedFiles }} 个 / {{ formatBytes(report.scannedBytes) }}</div>
        <div>命中 {{ report.matchedFiles }} 个 / {{ formatBytes(report.matchedBytes) }}</div>
        <div v-if="report.dryRun">当前为统计模式，未删除任何文件</div>
        <div v-else>已清理 {{ report.deletedFiles }} 个备份，释放 {{ formatBytes(report.freedBytes) }}</div>
        <div v-if="report.failedEntries > 0" class="text-amber-400">失败 {{ report.failedEntries }} 项（占用/权限）</div>
      </div>
    </div>
  </n-card>
</template>

<script setup lang="ts">
import { ref, computed } from 'vue';
import { useMessage, useDialog } from 'naive-ui';
import { Brush, Trash2 } from 'lucide-vue-next';
import { formatSmartBytesShort } from '@shared/utils/formatSmartBytes';
import type { FileBackupCleanupScope } from '@shared/bridge/hostBridge';
import { useFileBackupCleanup } from '../composables/useFileBackupCleanup';

const emit = defineEmits<{ (e: 'cleaned'): void }>();

const message = useMessage();
const dialog = useDialog();
const { sampling, cleaning, report, canCleanup, sample, purge } = useFileBackupCleanup();

const scope = ref<FileBackupCleanupScope>('expired');
const retentionDays = ref(30);

const scopeOptions = [
  { label: '只清过期', value: 'expired' },
  { label: '只清孤儿', value: 'orphan' },
  { label: '过期 + 孤儿', value: 'expiredAndOrphan' },
];

const scannedText = computed(() =>
  report.value ? `${report.value.scannedFiles} 个 / ${formatBytes(report.value.scannedBytes)}` : '加载中...'
);

function formatBytes(bytes: number): string {
  return formatSmartBytesShort(bytes);
}

async function handleSample(): Promise<void> {
  const res = await sample(retentionDays.value, scope.value);
  if (!res.ok) {
    message.error(res.message || '统计失败');
    return;
  }
  message.success(res.message || '统计完成');
}

function handlePurgeClick(): void {
  const current = report.value;
  if (!current) return;
  const matchedText = `${current.matchedFiles} 个备份（${formatBytes(current.matchedBytes)}）`;
  dialog.warning({
    title: '清理文件备份',
    content: `将删除 ${matchedText}，删除后无法用 undo_edit 恢复。确认继续？`,
    positiveText: '确认清理',
    negativeText: '取消',
    onPositiveClick: async () => {
      const res = await purge(retentionDays.value, scope.value);
      if (!res.ok) {
        message.error(res.message || '清理失败');
        return;
      }
      const r = res.data;
      message.success(r ? `已清理 ${r.deletedFiles} 个备份，释放 ${formatBytes(r.freedBytes)}` : '清理完成');
      emit('cleaned');
    },
  });
}
</script>
