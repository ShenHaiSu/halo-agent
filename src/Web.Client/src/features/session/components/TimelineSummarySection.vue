<template>
  <section v-if="flatTurns.length > 0 || pending" ref="rootRef" class="timeline-summary-section" data-testid="timeline-summary-section">
    <template v-for="turn in flatTurns" :key="turn.key">
      <CompactTurn v-if="isCompactTurn(turn)" :turn="turn" />
      <TimelineProcessBox
        v-else
        :ref="(el: unknown) => registerBox(turn.turnId, el)"
        :turn="turn"
        :hide-final="handoffActive && turn.key === lastTurnKey"
        :initial-markdown="handoffActive && turn.key === lastTurnKey ? handoffFinalText : finalSeedForTurn(turn)"
        :terminal-error="terminalErrorForTurn(turn)"
        @expand-change="onExpandChange"
        @user-menu="(ev, id) => emit('user-menu', ev, id)"
        @assistant-menu="(ev, id) => emit('assistant-menu', ev, id)"
        @retry="(id) => emit('retry-terminal', id)"
        @copy-error="(payload) => emit('copy-terminal-error', payload)"
      />
    </template>
    <PendingBubble
      v-if="pending"
      :pending="pending"
      @user-menu="emit('user-menu', $event, pendingKey)"
      @retry-pending="emit('retry-pending')"
    />
  </section>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import type { TurnSummary } from '@shared/bridge/hostBridge';
import { useTimelineNav } from '@features/agent/composables/useTimelineNav';
import CompactTurn from './CompactTurn.vue';
import TimelineProcessBox from './TimelineProcessBox.vue';
import PendingBubble from './PendingBubble.vue';
import type { PendingUser } from '../utils/pendingUser';
import { isCompactTurn } from '../utils/compactTurn';
import { setTurnExpanded } from '../utils/timelineExpansion';
import { flatBlocks, isEmptyTerminalTurn, summaryAnchorKeys } from '../utils/timelineSummary';
import type { FlatTimelineTurn } from '../utils/timelineSummary';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { registerTurnBox, registerAnchorTurn, clearReadyRegistry } from '@features/agent/composables/timelineReadyRegistry';

const props = defineProps<{
  summaries: TurnSummary[];
  pending?: PendingUser | null;
  /** 交接窗激活：隐藏刚完成轮在摘要区的正文，正文唯一实例由 Live 交接容器承担。 */
  handoffActive?: boolean;
  /** 交接期 Live 正文文本，喂给稳态盒作首帧 markdown 种子。 */
  handoffFinalText?: string;
  /** 瞬态错误：内存态末轮 lastError/lastErrorInfo，摘要区按 requestId 配对透传给末轮。 */
  transientError?: { code: string; message: string; httpStatus?: number | null; requestId: string } | null;
}>();

const emit = defineEmits<{
  (e: 'user-menu', ev: MouseEvent, turnId: string): void;
  (e: 'assistant-menu', ev: MouseEvent, turnId: string): void;
  (e: 'retry-pending'): void;
  (e: 'retry-terminal', turnId: string): void;
  (e: 'copy-terminal-error', payload: { code: string; message: string; httpStatus: number | null; requestId: string }): void;
}>();

const nav = useTimelineNav();
const rootRef = ref<HTMLElement | null>(null);
const flatTurns = computed(() => flatBlocks(props.summaries));
const workspaceStore = useWorkspaceStore();
/** 非交接轮同步种子：正文块缓存命中即首帧全文，未命中回空走原异步链路。 */
function finalSeedForTurn(turn: FlatTimelineTurn): string {
  try {
    if (isCompactTurn(turn)) return '';
    const blockId = String(turn?.finalBlockId || '').trim();
    if (!blockId) return '';
    const cached = workspaceStore.blockContentsCache?.[blockId];
    return String(cached?.markdown || '').trim();
  } catch {
    return '';
  }
}
// 交接窗里刚完成轮必是摘要最后一条（pendingUser 已在 finishTurn 清理），
// 只对这一条隐藏正文；历史轮正文照常显示。
const lastTurnKey = computed(() => flatTurns.value[flatTurns.value.length - 1]?.key ?? '');
/** 末轮按 lastRequestId 配对透传瞬态错误；非末轮/配对失败传 null，避免污染历史轮。 */
function terminalErrorForTurn(turn: FlatTimelineTurn): {
  code: string;
  message: string;
  httpStatus?: number | null;
  requestId: string;
} | null {
  try {
    const err = props.transientError;
    if (!err) return null;
    if (turn.key !== lastTurnKey.value) return null;
    const want = String(turn.lastRequestId || '').trim();
    const got = String(err.requestId || '').trim();
    if (!want || !got || want !== got) return null;
    if (String(turn.status || '').toLowerCase() !== 'error') return null;
    return err;
  } catch {
    return null;
  }
}
const pendingKey = computed(() => String(props.pending?.requestId || props.pending?.key || 'pending'));
const registered = ref<string[]>([]);

/** 同一 requestId 不应同时存在于摘要与 pending：命中只记 Warn，不在渲染层隐藏，避免掩盖 store 对账问题。 */
watch(
  [flatTurns, () => props.pending?.requestId],
  ([turns, requestId]) => {
    try {
      const rid = String(requestId || '').trim();
      if (!rid || !props.pending) return;
      const hit = turns.some((turn) => String(turn.lastRequestId || '').trim() === rid);
      if (hit) console.warn('[timeline-summary] pending duplicated with summary, expect store reconcile:', { requestId: rid });
    } catch {
      /* 诊断永不阻断渲染 */
    }
  },
  { immediate: true }
);

function registerBox(turnId: string, el: unknown): void {
  registerTurnBox(turnId, el);
}

/** 一次拉齐未命中的正文块填缓存；子盒随种子首帧渲染全文。失败静默，不阻断渲染。 */
async function prewarmFinalSeeds(): Promise<void> {
  try {
    const cache = workspaceStore.blockContentsCache ?? {};
    const ids: string[] = [];
    for (const t of flatTurns.value) {
      if (isCompactTurn(t)) continue;
      const fid = String(t.finalBlockId || '').trim();
      if (fid && !cache[fid] && !ids.includes(fid)) ids.push(fid);
    }
    if (ids.length) await workspaceStore.getBlockContents(ids);
  } catch {
    /* 预热失败不阻断渲染 */
  }
}

function onExpandChange(turnId: string, expanded: boolean): void {
  try {
    setTurnExpanded(turnId, expanded);
  } catch {
    /* quota counter never blocks render */
  }
}

function releaseAnchors(): void {
  for (const key of registered.value) {
    try {
      nav.unregister(key);
    } catch {
      /* 注册表释放失败不影响卸载 */
    }
  }
  registered.value = [];
}

function selectorEscape(value: string): string {
  return String(value).replace(/["\\]/g, (c) => `\\${c}`);
}

function collectAnchors(): void {
  releaseAnchors();
  const root = rootRef.value;
  if (!root) return;
  const keys: string[] = [];
  for (const turn of flatTurns.value) {
    const anchors = summaryAnchorKeys(turn.turnId, turn.finalBlockId);
    registerAnchorTurn(anchors.user, turn.turnId);
    registerAnchorTurn(anchors.process, turn.turnId);
    registerAnchorTurn(anchors.final, turn.turnId);
    const safeId = selectorEscape(turn.turnId);
    const turnEl = root.querySelector(`[data-turn-key="${safeId}"]`);
    if (turnEl instanceof HTMLElement) {
      nav.register(anchors.user, turnEl);
      keys.push(anchors.user);
    }
    if (isCompactTurn(turn)) continue;
    if (isEmptyTerminalTurn(turn)) continue; // 零块终态轮只注册 user 锚点，无过程/final 锚点
    const processEl = root.querySelector(`[data-testid="timeline-process-head-${safeId}"]`);
    if (processEl instanceof HTMLElement) {
      nav.register(anchors.process, processEl);
      keys.push(anchors.process);
    }
    const finalEl =
      root.querySelector(`[data-testid="timeline-final-${safeId}"]`) ??
      root.querySelector(`[data-testid="timeline-final-empty-${safeId}"]`);
    if (finalEl instanceof HTMLElement) {
      nav.register(anchors.final, finalEl);
      keys.push(anchors.final);
    }
  }
  registered.value = keys;
}

onMounted(() => {
  void nextTick(collectAnchors);
  void prewarmFinalSeeds();
});
watch([flatTurns, () => props.handoffActive], () => {
  clearReadyRegistry();
  void nextTick(collectAnchors);
  void prewarmFinalSeeds();
});
onUnmounted(releaseAnchors);
</script>

<style scoped>
.timeline-summary-section {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 0;
}
/* caption 已下线：摘要区顶部不再展示标题行 */
</style>
