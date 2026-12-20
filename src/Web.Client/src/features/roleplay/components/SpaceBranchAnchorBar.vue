<template>
  <section v-if="provenance" class="space-branch-anchor-bar" data-testid="space-branch-anchor-bar">
    <GitBranch class="space-branch-anchor-icon" aria-hidden="true" />
    <div class="space-branch-anchor-copy">
      <span data-testid="space-branch-anchor-text">{{ anchorText }}</span>
      <span v-if="marker" class="space-branch-marker" data-testid="space-branch-marker">{{ marker }}</span>
    </div>
    <button
      type="button"
      class="space-branch-return"
      data-testid="space-branch-return"
      :disabled="returnDisabled"
      :title="returnTitle"
      @click="emit('return')"
    >
      <ArrowLeft aria-hidden="true" />
      <span>返回原会话</span>
    </button>
  </section>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import { ArrowLeft, GitBranch } from 'lucide-vue-next';
import { branchMarkerLabel, branchProvenanceText, type HistoryBranchProvenance } from '@features/session/utils/historyAnchor';

const props = defineProps<{ provenance?: HistoryBranchProvenance | null }>();
const emit = defineEmits<{ (e: 'return'): void }>();

const anchorText = computed(() => {
  const provenance = props.provenance;
  if (!provenance) return '';
  if (provenance.sourceDeleted) return '分支自源会话（源已删）…';
  const text = branchProvenanceText(provenance);
  return provenance.anchorTurnNumber ? `${text} · 第 ${provenance.anchorTurnNumber} 回合` : text;
});
const marker = computed(() => (props.provenance?.branchDepth ? branchMarkerLabel(props.provenance.branchDepth) : ''));
const returnDisabled = computed(() => !props.provenance?.sourceSessionId || props.provenance.sourceDeleted);
const returnTitle = computed(() =>
  props.provenance?.sourceDeleted ? '源会话已删除，无法返回' : returnDisabled.value ? '原会话信息不可用' : '切换到原会话'
);
</script>

<style scoped>
.space-branch-anchor-bar {
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 0 0 12px;
  padding: 8px 10px;
  border: 1px solid var(--border-subtle, #e2e8f0);
  border-radius: 8px;
  background: var(--bg-elevated, #f1f5f9);
  color: var(--text-primary, #0f172a);
  font-size: 12px;
}
.space-branch-anchor-icon {
  width: 16px;
  height: 16px;
  flex: none;
  color: var(--accent-primary, #2563eb);
}
.space-branch-anchor-copy {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  min-width: 0;
  flex: 1;
}
.space-branch-marker {
  color: var(--accent-primary, #2563eb);
  font-family: monospace;
  font-size: 11px;
  word-break: break-all;
}
.space-branch-return {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  padding: 4px 8px;
  border: 1px solid var(--border-subtle, #cbd5e1);
  border-radius: 6px;
  background: transparent;
  color: inherit;
  font-size: 12px;
  cursor: pointer;
}
.space-branch-return svg {
  width: 14px;
  height: 14px;
}
.space-branch-return:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
</style>
