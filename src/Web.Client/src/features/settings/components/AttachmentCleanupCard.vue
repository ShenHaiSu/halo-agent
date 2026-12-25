<template>
  <n-card title="图片附件存储清理" size="small" data-testid="attachment-cleanup-card">
    <template #header-extra>
      <n-space :size="8">
        <n-button size="small" secondary :loading="loading" data-testid="attachment-stats-btn" @click="handleStats">
          <template #icon><Files class="w-3.5 h-3.5" /></template>
          统计附件（不删除）
        </n-button>
        <n-button
          size="small"
          secondary
          :loading="loading"
          :disabled="!canCleanupExpired"
          data-testid="attachment-purge-btn"
          @click="handlePurgeExpired"
        >
          <template #icon><Trash2 class="w-3.5 h-3.5" /></template>
          清理 {{ days }} 天前
        </n-button>
        <n-button size="small" type="error" ghost :loading="loading" data-testid="attachment-blob-purge-btn" @click="handlePurgeAll">
          <template #icon><Trash2 class="w-3.5 h-3.5" /></template>
          一键清空全局附件
        </n-button>
      </n-space>
    </template>

    <div class="space-y-1.5 text-[11px] font-mono">
      <div class="flex items-center gap-2 flex-wrap">
        <n-input-number v-model:value="days" :min="1" :max="3650" size="small" class="w-28" />
        <span class="text-secondary">天内附件视为超期</span>
      </div>
      <div class="text-secondary font-mono break-all">全局 blob 目录：{{ globalDirDisplay }}</div>
      <div data-testid="attachment-blob-usage-text">全局 blob 占用 {{ formatBytes(globalBytes) }} / {{ globalCount }} 个文件</div>
      <div data-testid="attachment-session-usage-text">
        会话附件区占用 {{ formatBytes(sessionAttachmentBytes) }} / {{ sessionAttachmentFileCount }} 个文件
      </div>
      <div class="text-secondary">全局 blob 为跨会话共享副本；清理它不影响会话目录中的图片引用文件，但会失去跨会话去重收益。</div>
      <div v-if="report" class="setting-inset p-2.5 space-y-1" data-testid="attachment-report">
        <div>扫描：{{ report.scannedFiles }} 个 / {{ formatBytes(report.scannedBytes) }}</div>
        <div>超期：{{ report.expiredFiles }} 个 / {{ formatBytes(report.expiredBytes) }}</div>
        <div>{{ report.dryRun ? '当前为统计模式，未删除任何文件' : `已删除 ${report.deletedFiles} 个文件` }}</div>
      </div>
    </div>
  </n-card>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue';
import { useMessage, useDialog } from 'naive-ui';
import { Files, Trash2 } from 'lucide-vue-next';
import { useSystemStore } from '@/stores/systemStore';
import { formatSmartBytesShort } from '@shared/utils/formatSmartBytes';
import type { BridgeResponse, StorageBreakdown } from '@shared/bridge/hostBridge';
import { parseAttachmentReport, type AttachmentReportView } from '../composables/storageDisplay';

const props = defineProps<{ breakdown: StorageBreakdown | null }>();
const emit = defineEmits<{ refreshed: [] }>();

const systemStore = useSystemStore();
const message = useMessage();
const dialog = useDialog();

const days = ref(30);
const loading = ref(false);
const report = ref<AttachmentReportView | null>(null);
const canCleanupExpired = computed(() => !!report.value && report.value.expiredFiles > 0);

const globalDirDisplay = computed(() => `${systemStore.storageConfig?.dataRootPath || 'C:\\HaloAgentData'}\\attachments`);
const globalUsage = computed(() => props.breakdown?.items.find((item) => item.name === 'attachments'));
const globalBytes = computed(() => globalUsage.value?.sizeBytes ?? 0);
const globalCount = computed(() => globalUsage.value?.fileCount ?? 0);
const sessionUsage = computed(() => props.breakdown?.items.find((item) => item.name === 'sessions'));
const sessionAttachmentBytes = computed(() => sessionUsage.value?.sessionAttachmentBytes ?? 0);
const sessionAttachmentFileCount = computed(() => sessionUsage.value?.sessionAttachmentFileCount ?? 0);

function formatBytes(bytes: number): string {
  return formatSmartBytesShort(bytes);
}

async function runCleanup(retentionDays: number, dryRun: boolean, deleteAll: boolean, successText: string): Promise<void> {
  if (loading.value) return;
  loading.value = true;
  try {
    const res: BridgeResponse<string> = await systemStore.cleanupImageAttachments(retentionDays, dryRun, null, deleteAll, true, false);
    if (!res.ok) {
      message.error(res.message || '附件清理失败');
      return;
    }
    report.value = parseAttachmentReport(res.data);
    message.success(res.message || successText);
    emit('refreshed');
  } finally {
    loading.value = false;
  }
}

function handleStats(): void {
  void runCleanup(30, true, false, '统计完成');
}

function handlePurgeExpired(): void {
  const current = report.value;
  if (!current || current.expiredFiles <= 0) return;
  dialog.warning({
    title: '确认清理超期全局附件',
    content: `将删除全局 blob 目录中 ${current.expiredFiles} 个超期附件（${formatBytes(current.expiredBytes)}），此操作不可撤销。`,
    positiveText: '确认清理',
    negativeText: '取消',
    onPositiveClick: () => runCleanup(days.value, false, false, '清理完成'),
  });
}

function handlePurgeAll(): void {
  dialog.warning({
    title: '确认清空全局附件',
    content: '将永久删除全局 blob 目录中的全部文件，此操作不可撤销；会话目录中的图片引用文件不受影响。',
    positiveText: '确认清空',
    negativeText: '取消',
    onPositiveClick: () => runCleanup(30, false, true, '清空完成'),
  });
}
</script>
