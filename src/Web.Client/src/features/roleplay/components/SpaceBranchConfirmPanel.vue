<template>
  <div v-if="visible" class="space-branch-mask" data-testid="space-branch-confirm-panel" @click.self="emit('cancel')">
    <section class="space-branch-panel" role="dialog" aria-modal="true" :aria-label="title">
      <header class="space-branch-header">
        <div class="space-branch-heading">
          <GitBranch class="space-branch-icon" aria-hidden="true" />
          <h2 data-testid="space-branch-title">{{ title }}</h2>
        </div>
        <button
          type="button"
          class="space-branch-close"
          data-testid="space-branch-cancel"
          aria-label="取消分支"
          :disabled="loading"
          @click="emit('cancel')"
        >
          <X aria-hidden="true" />
        </button>
      </header>

      <div class="space-branch-body">
        <div class="space-branch-anchor" data-testid="space-branch-anchor">
          <span class="space-branch-label">锚点消息</span>
          <p>{{ target?.anchorText || '（无消息摘要）' }}</p>
        </div>

        <div v-if="activeSnapshot" class="space-branch-snapshot" data-testid="space-branch-snapshot">
          <div class="space-branch-snapshot-row" data-testid="space-branch-card">
            <IdCard aria-hidden="true" />
            <span>{{ activeSnapshot.cardName || '未命名角色卡' }} · {{ lockLabel }}</span>
            <Lock v-if="activeSnapshot.cardLocked === true" class="space-branch-lock" data-testid="space-branch-lock" aria-hidden="true" />
            <LockOpen
              v-else-if="activeSnapshot.cardLocked === false"
              class="space-branch-lock"
              data-testid="space-branch-unlocked"
              aria-hidden="true"
            />
          </div>
          <div class="space-branch-snapshot-row" data-testid="space-branch-worldbook">
            <BookOpen aria-hidden="true" />
            <span>世界书 {{ activeSnapshot.worldbookCount }} 条，含模型写入 {{ activeSnapshot.modelWriteCount }} 条</span>
          </div>
          <div class="space-branch-snapshot-row" data-testid="space-branch-events">
            <ScrollText aria-hidden="true" />
            <span>事件 {{ activeSnapshot.eventCount }} 条</span>
          </div>
          <div class="space-branch-snapshot-row" data-testid="space-branch-frozen-at">
            <Clock3 aria-hidden="true" />
            <span>固化时点 {{ frozenAt }}</span>
          </div>
        </div>
        <div v-else class="space-branch-pending" data-testid="space-branch-snapshot-pending">
          快照信息将由宿主校验，确认前不会创建或切换会话。
        </div>

        <p class="space-branch-explainer" data-testid="space-branch-explainer">
          {{ explainer }}
        </p>
        <div v-if="error || blockedCode" class="space-branch-error" data-testid="space-branch-error" role="alert">
          <span v-if="errorCode || blockedCode" class="space-branch-error-code">{{ errorCode || blockedCode }}</span>
          <span>{{ error || disabledText }}</span>
        </div>
        <div v-if="loading" class="space-branch-loading" data-testid="space-branch-loading" aria-live="polite">
          <LoaderCircle class="space-branch-spin" aria-hidden="true" />
          <span>正在创建独立分支会话…</span>
        </div>
      </div>

      <footer class="space-branch-footer">
        <button type="button" class="space-branch-button space-branch-button-secondary" :disabled="loading" @click="emit('cancel')">
          取消
        </button>
        <button
          type="button"
          class="space-branch-button space-branch-button-primary"
          data-testid="space-branch-confirm"
          :disabled="confirmDisabled"
          @click="emit('confirm')"
        >
          <GitBranch aria-hidden="true" />
          <span>确认分支</span>
        </button>
      </footer>
    </section>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import { BookOpen, Clock3, GitBranch, IdCard, LoaderCircle, Lock, LockOpen, ScrollText, X } from 'lucide-vue-next';
import { roleplayErrorMessage } from '@shared/bridge/protocol/errors';
import type { HistoryBranchContext, HistoryBranchSnapshot } from '@features/session/utils/historyAnchor';

const props = withDefaults(
  defineProps<{
    visible?: boolean;
    target?: HistoryBranchContext | null;
    snapshot?: HistoryBranchSnapshot | null;
    loading?: boolean;
    error?: string | null;
    errorCode?: string | null;
    disabledReason?: string | null;
  }>(),
  {
    visible: false,
    target: null,
    snapshot: null,
    loading: false,
    error: null,
    errorCode: null,
    disabledReason: null,
  }
);
const emit = defineEmits<{ (e: 'confirm' | 'cancel'): void }>();

const activeSnapshot = computed(() => props.snapshot ?? props.target?.snapshot ?? null);
const title = computed(() => {
  const turn = props.target?.turnNumber || 0;
  return turn > 0 ? `从第 ${turn} 回合分支` : '从当前回合分支';
});
const explainer = computed(() => {
  const turn = props.target?.turnNumber || 0;
  const prefix = turn > 0 ? `新会话将从第 ${turn} 回合结束时的世界状态继续` : '新会话将从当前回合结束时的世界状态继续';
  return `${prefix}；此后变化不串入，分支修改与原会话互不影响`;
});
const blockedCode = computed(() => {
  const explicit = props.target?.errorCode;
  if (explicit) return explicit;
  if (props.target?.setupComplete === false) return 'ROLEPLAY_BRANCH_UNCONFIGURED';
  if (props.target?.snapshotAvailable === false || props.disabledReason === 'ROLEPLAY_BRANCH_NO_SNAPSHOT') {
    return 'ROLEPLAY_BRANCH_NO_SNAPSHOT';
  }
  return props.disabledReason?.startsWith('ROLEPLAY_') ? props.disabledReason : '';
});
const disabledText = computed(() => props.disabledReason || (blockedCode.value ? roleplayErrorMessage(blockedCode.value) : ''));
const confirmDisabled = computed(
  () => props.loading || !!props.disabledReason || !!blockedCode.value || !props.target?.sessionId || !props.target.anchorMessageId
);
const lockLabel = computed(() => {
  const locked = activeSnapshot.value?.cardLocked;
  return locked === true ? '已锁定' : locked === false ? '未锁定' : '锁态待确认';
});
const frozenAt = computed(() => {
  const value = activeSnapshot.value?.frozenAtUtc || '';
  if (!value) return '待宿主提供';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString('zh-CN', { hour12: false });
});
</script>

<style src="./SpaceBranchConfirmPanel.css"></style>
