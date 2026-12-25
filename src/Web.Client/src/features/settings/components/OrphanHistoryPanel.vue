<template>
  <n-card v-if="visible" size="small" data-testid="orphan-history-panel">
    <template #header>
      <div class="flex items-center gap-2 text-xs font-medium">
        <AlertTriangle class="w-3.5 h-3.5 text-amber-400" />
        <span>未登记历史库（孤儿）</span>
        <n-tag size="tiny" :bordered="false" type="warning" data-testid="orphan-history-count">
          {{ health.items.length }}
        </n-tag>
        <span class="text-[11px] text-secondary font-normal">仅确认删除或按 1 / 7 / 30 天静默</span>
      </div>
    </template>

    <div class="space-y-2">
      <div
        v-for="item in health.items"
        :key="item.workspaceId"
        class="border border-subtle rounded px-2 py-1.5 space-y-1 text-[11px]"
        :data-testid="`orphan-history-row-${item.workspaceId}`"
      >
        <div class="flex items-center gap-2 flex-wrap">
          <span class="font-mono text-primary">{{ item.workspaceId }}</span>
          <n-tag size="tiny" :bordered="false" type="warning" :data-testid="`orphan-history-unregistered-${item.workspaceId}`">
            未登记 / 孤儿
          </n-tag>
          <n-tag
            v-if="item.forceAlert"
            size="tiny"
            :bordered="false"
            type="error"
            :data-testid="`orphan-history-force-alert-${item.workspaceId}`"
          >
            连续失败 {{ item.consecutiveFailureCount }} 次 · 强制提醒
          </n-tag>
          <n-tag
            v-else-if="snoozeInfo(item)"
            size="tiny"
            :bordered="false"
            type="default"
            :data-testid="`orphan-history-snooze-tag-${item.workspaceId}`"
          >
            已静默，剩余 {{ snoozeInfo(item)?.days }} 天
          </n-tag>
          <n-tag v-else size="tiny" :bordered="false" type="info" :data-testid="`orphan-history-open-tag-${item.workspaceId}`">
            未处理
          </n-tag>
          <span class="font-mono text-secondary">{{ formatSmartBytesShort(item.sizeBytes) }}</span>
        </div>
        <div class="font-mono text-secondary break-all" :data-testid="`orphan-history-path-${item.workspaceId}`">
          {{ item.databasePath }}
        </div>
        <div class="flex items-center gap-1.5 flex-wrap">
          <n-button
            size="tiny"
            type="error"
            ghost
            :disabled="health.busy"
            :data-testid="`orphan-history-delete-btn-${item.workspaceId}`"
            @click="onDelete(item)"
          >
            删除
          </n-button>
          <n-button
            v-for="days in SNOOZE_DAYS"
            :key="days"
            size="tiny"
            text
            :disabled="health.busy"
            :data-testid="`orphan-history-snooze-${days}-${item.workspaceId}`"
            @click="onSnooze(item, days)"
          >
            {{ days }} 天不提醒
          </n-button>
          <n-button size="tiny" text :data-testid="`orphan-history-copy-id-${item.workspaceId}`" @click="onCopyId(item.workspaceId)">
            复制 ID
          </n-button>
        </div>
      </div>

      <div v-if="snoozedItems.length > 0" class="border-t border-subtle pt-2 space-y-1.5" data-testid="orphan-history-snooze-manager">
        <div class="flex items-center justify-between gap-2">
          <span class="text-[11px] font-medium text-secondary">静默管理（静默期仍可手动删除）</span>
          <n-button
            size="tiny"
            text
            type="primary"
            :disabled="health.busy"
            data-testid="orphan-history-reset-snoozes"
            @click="onResetAllSnoozes"
          >
            全部重置
          </n-button>
        </div>
        <div v-for="item in snoozedItems" :key="item.workspaceId" class="flex items-center gap-2 flex-wrap text-[11px] font-mono">
          <span>{{ item.workspaceId }}</span>
          <span class="text-secondary">剩余 {{ snoozeInfo(item)?.days }} 天</span>
          <n-button
            size="tiny"
            text
            type="primary"
            :disabled="health.busy"
            :data-testid="`orphan-history-unsnooze-${item.workspaceId}`"
            @click="onSnooze(item, 0)"
          >
            取消静默 / 立即提醒
          </n-button>
        </div>
      </div>
    </div>
  </n-card>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue';
import { useDialog, useMessage } from 'naive-ui';
import { AlertTriangle } from 'lucide-vue-next';
import { isBridgeMock, type OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';
import { formatSmartBytesShort } from '@shared/utils/formatSmartBytes';
import { copyTextToClipboard } from '@features/session/utils/historyAnchor';
import { useWorkspaceHealthStore } from '@/stores/workspaceHealthStore';
import { describeOrphanDeleteConfirm, isSnoozed, remainingSnoozeDays } from '../utils/workspaceHealth';

const SNOOZE_DAYS = [1, 7, 30] as const;

const health = useWorkspaceHealthStore();
const message = useMessage();
const dialog = useDialog();
const nowMs = ref(Date.now());

const visible = computed(() => !isBridgeMock() && health.scanState !== 'unsupported' && health.items.length > 0);

function snoozeInfo(item: OrphanWorkspaceHistoryItem): { days: number } | null {
  const entry = health.snoozes[item.workspaceId.toLowerCase()];
  if (!entry || !isSnoozed(item.workspaceId, nowMs.value, health.snoozes)) return null;
  return { days: remainingSnoozeDays(entry.untilMs, nowMs.value) };
}

const snoozedItems = computed(() => health.items.filter((item) => snoozeInfo(item) !== null));

function onDelete(item: OrphanWorkspaceHistoryItem): void {
  if (health.busy) return;
  dialog.warning({
    title: '删除未登记的历史库',
    content: describeOrphanDeleteConfirm(item),
    positiveText: '确认删除（不可恢复）',
    negativeText: '取消',
    onPositiveClick: async () => {
      const res = await health.deleteOrphan(item.workspaceId);
      if (res?.ok) {
        message.success(`已删除未登记历史库 ${item.workspaceId}`);
        return;
      }
      const data = res?.data;
      const reason = data?.errorCode || (data?.failedPaths?.length ? data.failedPaths.join('、') : '') || res?.message || '删除失败';
      message.error(reason);
    },
  });
}

async function onSnooze(item: OrphanWorkspaceHistoryItem, days: number): Promise<void> {
  if (health.busy) return;
  const res = await health.snoozeOrphan(item.workspaceId, days);
  if (res?.ok) {
    nowMs.value = Date.now();
    message.success(days === 0 ? `已取消静默，立即提醒 ${item.workspaceId}` : `已静默 ${days} 天，不再提醒 ${item.workspaceId}`);
  } else {
    message.error(res?.message || '静默设置失败');
  }
}

async function onResetAllSnoozes(): Promise<void> {
  const targets = [...snoozedItems.value];
  for (const item of targets) {
    await onSnooze(item, 0);
  }
}

function onCopyId(id: string): void {
  void copyTextToClipboard(id).then((ok) => {
    if (ok) message.success(`已复制工作区 ID：${id}`);
    else message.info('剪贴板复制失败，请手动复制');
  });
}
</script>
