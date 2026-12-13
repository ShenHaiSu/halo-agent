<template>
  <div class="timeline-turn min-w-0" :data-turn-key="turn.turnId" :data-testid="`timeline-turn-${turn.turnId}`">
    <div v-if="turn.userContent || turn.userPreview" class="flex justify-end turn-user-slot">
      <div
        class="max-w-[85%] rounded-lg bg-elevated border border-subtle px-3.5 py-2.5 app-text-body text-primary whitespace-pre-wrap break-words select-text min-w-0"
        @contextmenu.prevent="emit('user-menu', $event, turn.turnId)"
      >
        {{ turn.userContent || turn.userPreview }}
      </div>
    </div>
    <div
      v-if="!emptyTerminal"
      class="rounded-r-md bg-[var(--reasoning-bg)] border-l-2 overflow-hidden mt-1 turn-process-slot"
      :class="turn.failed > 0 ? 'border-rose-500' : 'border-indigo-500/70'"
      data-testid="timeline-process-box"
    >
      <div
        class="flex items-center justify-between px-2.5 h-7 cursor-pointer select-none"
        :data-testid="`timeline-process-head-${turn.turnId}`"
        @click="toggle"
      >
        <span class="flex items-center gap-1.5 text-[11px] text-[var(--reasoning-text)] min-w-0">
          <span aria-hidden="true">{{ badge }}</span>
          <span class="truncate">过程内容</span>
          <span v-if="label"> · {{ label }}</span>
        </span>
        <span class="flex items-center gap-1 text-[11px] opacity-80 shrink-0">
          <span>{{ expanded ? '点击折叠' : '点击展开' }}</span>
        </span>
      </div>
    </div>
    <div
      v-if="expanded"
      class="mt-1 rounded-md border border-subtle bg-surface/40 px-3 py-2 min-w-0 timeline-process-body turn-earlier-slot"
      :data-testid="`timeline-process-body-${turn.turnId}`"
    >
      <div v-if="loading" class="text-[11px] text-secondary">过程块加载中…</div>
      <div v-else-if="loadError" class="text-[11px] text-secondary">
        {{ loadError }}
        <button class="underline ml-1" @click.stop="reload">重试</button>
      </div>
      <div v-else-if="orderedBlocks.length === 0" class="text-[11px] text-secondary whitespace-pre-wrap break-words select-text">
        {{ emptyText }}
      </div>
      <div v-else class="flex flex-col gap-1.5">
        <!-- 块序唯一真相源：顺序 = orderedBlocks 序（请求返回序即渲染序）。
              禁止拆成“工具一组、其余一组”的多个循环，那会按类型重排（回归见 TimelineProcessBox.spec.ts“盒内渲染序”）。 -->
        <template v-for="it in historyItems" :key="it.key">
          <div
            v-if="it.kind === 'tool'"
            :data-hi-kind="it.kind"
            :data-testid="`timeline-tool-call-${it.group.callId}`"
            @click="ensureToolResult(it.group)"
          >
            <ToolCallCard :card="historyCardFor(it.group)" :default-collapsed="true" />
          </div>
          <div
            v-else-if="it.kind === 'tool_result'"
            :data-hi-kind="it.kind"
            class="text-[11px] whitespace-pre-wrap break-words select-text"
          >
            {{ resultPreviewOf(it.block) }}
          </div>
          <ReasoningText v-else-if="it.kind === 'reasoning'" :data-hi-kind="it.kind" :raw="plainTextOf(it.block)" />
          <div v-else :data-hi-kind="it.kind" class="text-[11px] whitespace-pre-wrap break-words select-text">
            {{ plainTextOf(it.block) }}
          </div>
        </template>
        <div v-if="missing.length > 0" class="text-[11px] text-secondary opacity-70">（{{ missing.length }} 个块已删除，仅保留占位）</div>
      </div>
    </div>
    <div
      v-if="!expanded && !emptyTerminal"
      class="timeline-process-placeholder turn-earlier-slot"
      :data-testid="`timeline-process-placeholder-${turn.turnId}`"
      aria-hidden="true"
    />
    <div
      v-if="emptyTerminal && !hideFinal"
      class="mt-1 text-[11px] text-secondary turn-final-slot"
      :data-testid="`timeline-terminal-empty-${turn.turnId}`"
    >
      {{ emptyTerminalText }}
      <div v-if="errorGuide" class="mt-1 opacity-90">{{ errorGuide }}</div>
      <div v-if="String(turn.status || '').toLowerCase() === 'error'" class="mt-1 flex items-center gap-2">
        <button type="button" class="underline" :data-testid="`turn-retry-btn-${turn.turnId}`" @click.stop="onTerminalRetry">
          重试本轮
        </button>
        <button type="button" class="underline opacity-80" :data-testid="`turn-copy-error-${turn.turnId}`" @click.stop="onTerminalCopy">
          复制错误
        </button>
      </div>
    </div>
    <template v-if="!hideFinal && !emptyTerminal">
      <div
        v-if="hasFinalBlock"
        class="mt-1 app-text-body leading-relaxed text-primary break-words select-text markdown-body min-w-0 turn-final-slot"
        :data-testid="`timeline-final-${turn.turnId}`"
        @contextmenu.prevent="emit('assistant-menu', $event, turn.turnId)"
      >
        <!-- 有正文（含交接种子）就一直渲染同一份 markdown：后台对账不换 DOM、不闪加载态/preview。 -->
        <template v-if="finalMarkdown">
          <MarkdownStreamBlocks :text="finalMarkdown" :cache-key="finalCacheKey" />
          <span
            v-if="finalError"
            class="inline-flex items-center gap-1 text-[11px] text-secondary opacity-80"
            :data-testid="`timeline-final-reconcile-error-${turn.turnId}`"
          >
            正文对账失败
            <button class="underline" :data-testid="`timeline-final-retry-${turn.turnId}`" @click.stop="reloadFinal">重试</button>
          </span>
        </template>
        <div
          v-else-if="finalLoading"
          class="text-[11px] text-secondary final-loading-skeleton"
          :data-testid="`timeline-final-loading-${turn.turnId}`"
        >
          全文加载中…<span v-if="turn.finalPreview" class="opacity-70">{{ turn.finalPreview }}</span>
        </div>
        <div v-else-if="finalError" class="text-[11px] text-secondary" :data-testid="`timeline-final-error-${turn.turnId}`">
          {{ finalError }}
          <button class="underline ml-1" :data-testid="`timeline-final-retry-${turn.turnId}`" @click.stop="reloadFinal">重试</button>
        </div>
        <div v-else-if="finalMissing" class="text-[11px] text-secondary opacity-70" :data-testid="`timeline-final-missing-${turn.turnId}`">
          正文块已删除，仅保留摘要：<span v-if="turn.finalPreview">{{ turn.finalPreview }}</span
          ><span v-else>（无摘要）</span>
        </div>
        <div v-else-if="turn.finalPreview" class="whitespace-pre-wrap">{{ turn.finalPreview }}</div>
        <div v-else class="text-[12px] text-secondary">本轮无正文，{{ turn.tools }} 个工具</div>
      </div>
      <div
        v-else-if="turn.finalPreview"
        class="mt-1 app-text-body leading-relaxed text-primary break-words select-text markdown-body min-w-0 turn-final-slot"
        :data-testid="`timeline-final-${turn.turnId}`"
        @contextmenu.prevent="emit('assistant-menu', $event, turn.turnId)"
      >
        {{ turn.finalPreview }}
      </div>
      <div
        v-else
        class="mt-1 text-[12px] text-secondary turn-final-slot"
        :data-testid="`timeline-final-empty-${turn.turnId}`"
        @contextmenu.prevent="emit('assistant-menu', $event, turn.turnId)"
      >
        本轮无正文，{{ turn.tools }} 个工具
      </div>
    </template>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
import type { FlatTimelineTurn } from '@features/session/utils/timelineSummary';
import {
  errorGuideOf,
  isEmptyTerminalTurn,
  processBoxLabel,
  statusBadge,
  terminalErrorText,
} from '@features/session/utils/timelineSummary';
import type { TimelineBlockContent } from '@shared/bridge/hostBridge';
import type { AgentToolCard } from '@features/agent/stores/model';
import MarkdownStreamBlocks from '@features/agent/components/MarkdownStreamBlocks.vue';
import ToolCallCard from '@features/agent/components/ToolCallCard.vue';
import ReasoningText from '@shared/ui/ReasoningText.vue';
import { trimBlankEdges } from '@shared/utils/trimBlank';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { setTurnExpanded } from '../utils/timelineExpansion';

const props = defineProps<{
  turn: FlatTimelineTurn;
  /** 交接期 Live 正文已在场，稳态盒首帧隐藏 final 槽，避免同一份正文渲染两遍。 */
  hideFinal?: boolean;
  /** 交接期由 Live 正文直接喂入的 markdown 种子；有值时不再异步取，首帧即全文。 */
  initialMarkdown?: string;
  /** 瞬态错误：内存态 lastError 按 requestId 配对透传，持久化到达前兜底显示。 */
  terminalError?: { code: string; message: string; httpStatus?: number | null; requestId?: string } | null;
}>();

const emit = defineEmits<{
  (e: 'expand-change', turnId: string, expanded: boolean): void;
  (e: 'user-menu', ev: MouseEvent, turnId: string): void;
  (e: 'assistant-menu', ev: MouseEvent, turnId: string): void;
  (e: 'retry', turnId: string): void;
  (e: 'copy-error', payload: { code: string; message: string; httpStatus: number | null; requestId: string }): void;
}>();

const expanded = ref(false);
const loading = ref(false);
const loadError = ref('');
const blockMap = ref<Record<string, TimelineBlockContent>>({});
const blockOrder = ref<string[]>([]);
const missing = ref<string[]>([]);
const loadedResultText = ref<Record<string, string>>({});
const loadedResultSuccess = ref<Record<string, boolean>>({});
let loadedOnce = false;
const pendingToolFetch = ref<Record<string, boolean>>({});

const ws = useWorkspaceStore();

const badge = computed(() => statusBadge(props.turn.status));
const label = computed(() => processBoxLabel(props.turn));
/** 零块终态轮：隐藏过程盒与正文空态，只保留一行紧凑终态行。 */
const emptyTerminal = computed(() => isEmptyTerminalTurn(props.turn));
const persistedErrorText = computed(() => terminalErrorText(props.turn));
const errorGuide = computed(() => errorGuideOf(props.turn));
const transientError = computed(() => {
  const err = props.terminalError;
  if (!err) return null;
  const want = String(props.turn.lastRequestId || '').trim();
  const got = String(err.requestId || '').trim();
  if (want && got && want !== got) return null;
  return err;
});
const emptyTerminalText = computed(() => {
  if (String(props.turn.status || '').toLowerCase() !== 'error') return '已停止，未生成回复';
  // 持久化优先：有码文即显；否则瞬态内存态兜底；都无才回退固定文案。
  if (persistedErrorText.value && persistedErrorText.value !== '本轮失败，未生成回复') return persistedErrorText.value;
  const err = transientError.value;
  if (err) {
    const message = String(err.message || '').trim();
    const code = String(err.code || '').trim();
    const http = typeof err.httpStatus === 'number' ? err.httpStatus : null;
    const head = message || '本轮失败，未生成回复';
    if (!code && http === null) return head;
    const tail = [
      code ? `（${code}` : '',
      http !== null ? `${code ? ' · ' : '（'}HTTP ${http}` : '',
      code || http !== null ? '）' : '',
    ].join('');
    return tail ? `${head}${tail}` : head;
  }
  return persistedErrorText.value || '本轮失败，未生成回复';
});
const terminalCopyPayload = computed(() => {
  const code = String(props.turn.errorCode || transientError.value?.code || '').trim();
  const message = String(props.turn.errorMessage || transientError.value?.message || '').trim();
  const http =
    typeof props.turn.httpStatus === 'number'
      ? props.turn.httpStatus
      : typeof transientError.value?.httpStatus === 'number'
        ? transientError.value.httpStatus
        : null;
  return {
    code,
    message,
    httpStatus: http,
    requestId: String(props.turn.lastRequestId || transientError.value?.requestId || ''),
  };
});
function onTerminalRetry(): void {
  emit('retry', props.turn.turnId);
}
function onTerminalCopy(): void {
  emit('copy-error', {
    code: terminalCopyPayload.value.code,
    message: terminalCopyPayload.value.message,
    httpStatus: terminalCopyPayload.value.httpStatus,
    requestId: terminalCopyPayload.value.requestId,
  });
}
const emptyText = computed(() => {
  if (props.turn.tools > 0) return `共 ${props.turn.blocks} 个过程块，${props.turn.tools} 个工具调用。`;
  return '暂无过程内容。';
});

const orderedBlocks = computed<TimelineBlockContent[]>(() => {
  const out: TimelineBlockContent[] = [];
  for (const id of blockOrder.value) {
    const b = blockMap.value[id];
    if (b) out.push(b);
  }
  return out;
});

const historyItems = computed<HistoryItem[]>(() => buildHistoryItems(orderedBlocks.value));

interface HistoryItem {
  key: string;
  kind: 'text' | 'reasoning' | 'tool' | 'tool_result';
  block: TimelineBlockContent;
  group: ToolGroup;
}

/** 工具声明块类型：生产真相为 tool_call，tool 仅兼容旧内存存根与旧单测。 */
const TOOL_DECL_KINDS: ReadonlySet<string> = new Set(['tool_call', 'tool']);

interface ToolGroup {
  callId: string;
  callBlock: TimelineBlockContent | null;
  resultBlock: TimelineBlockContent | null;
}

function buildHistoryItems(blocks: TimelineBlockContent[]): HistoryItem[] {
  const out: HistoryItem[] = [];
  const callResult = new Map<string, TimelineBlockContent>();
  for (const b of blocks) {
    const kind = String((b as unknown as { kind?: unknown }).kind || 'text');
    if (TOOL_DECL_KINDS.has(kind)) {
      const callId = String((b as unknown as { callId?: unknown }).callId || (b as unknown as { blockId?: unknown }).blockId || '');
      out.push({ key: `tool-${callId}`, kind: 'tool', block: b, group: { callId, callBlock: b, resultBlock: null } });
      continue;
    }
    if (kind === 'tool_result') {
      const callId = String((b as unknown as { callId?: unknown }).callId || '');
      if (callId) callResult.set(callId, b);
      continue;
    }
    if (kind === 'reasoning') {
      out.push({
        key: `reasoning-${String((b as unknown as { blockId?: unknown }).blockId || out.length)}`,
        kind: 'reasoning',
        block: b,
        group: { callId: '', callBlock: null, resultBlock: null },
      });
      continue;
    }
    out.push({
      key: `text-${String((b as unknown as { blockId?: unknown }).blockId || out.length)}`,
      kind: 'text',
      block: b,
      group: { callId: '', callBlock: null, resultBlock: null },
    } as HistoryItem);
  }
  for (const it of out) {
    if (it.kind === 'tool') {
      const res = callResult.get(it.group.callId);
      if (res) it.group.resultBlock = res;
    }
  }
  return out;
}
function toAgentToolCard(group: ToolGroup, turn: FlatTimelineTurn): AgentToolCard {
  const call = group.callBlock as unknown as { functionName?: unknown; argsJson?: unknown; markdown?: unknown } | null;
  const res = group.resultBlock as TimelineBlockContent | null;
  const functionName = String(call?.functionName || (res as unknown as { functionName?: unknown })?.functionName || 'tool');
  const argsJson = String(call?.argsJson || call?.markdown || '');
  const resultText = String(res?.resultText || res?.markdown || res?.preview || '');
  return {
    callId: group.callId,
    functionName,
    argsJson,
    status: 'done',
    resultText,
    exitCode: null,
    durationMs: Number(turn.durationMs || 0) || null,
    iteration: 0,
    receivedBytes: 0,
    images: [],
  };
}
function plainTextOf(b: TimelineBlockContent): string {
  const s = trimBlankEdges(String(b.markdown || b.preview || ''));
  return s.length > 4000 ? s.slice(0, 4000) + '\n…（已截断，展开工具卡查看全文）' : s;
}

function resultPreviewOf(b: TimelineBlockContent): string {
  if (b.resultRef) return `工具结果较大，已落盘（${b.resultRef}），点击工具卡按需加载全文。`;
  const s = trimBlankEdges(String(b.resultText || b.markdown || b.preview || ''));
  return s.length > 2000 ? s.slice(0, 2000) + '\n…（结果过长已截断）' : s || '（空结果）';
}

function historyCardFor(group: ToolGroup): AgentToolCard {
  const base = toAgentToolCard(group, props.turn);
  const override = loadedResultText.value[group.callId];
  const card = override !== undefined ? { ...base, resultText: override } : base;
  const lazySuccess = loadedResultSuccess.value[group.callId];
  if (lazySuccess === true || lazySuccess === false) {
    return { ...card, status: lazySuccess ? 'done' : 'error' };
  }
  return card;
}

async function ensureToolResult(group: ToolGroup): Promise<void> {
  const callId = String(group?.callId || '').trim();
  if (!callId) return;
  if (loadedResultText.value[callId] !== undefined) return;
  if (pendingToolFetch.value[callId]) return;
  const resultBlock = group.resultBlock;
  const hasRef = !!String(resultBlock?.resultRef || '').trim();
  const hasText = !!String(resultBlock?.resultText || '');
  if (!hasRef || hasText) return;
  const fetcher = (
    ws as unknown as {
      getToolResult?: (turnId: string, cId: string) => Promise<{ resultText?: string | null; success?: boolean | null } | null>;
    }
  ).getToolResult;
  if (typeof fetcher !== 'function') return;
  pendingToolFetch.value = { ...pendingToolFetch.value, [callId]: true };
  try {
    const res = await fetcher.call(ws, props.turn.turnId, callId);
    const text = String((res as unknown as { resultText?: string | null })?.resultText ?? '');
    loadedResultText.value = { ...loadedResultText.value, [callId]: text };
    const lazySuccess = (res as unknown as { success?: boolean | null })?.success;
    if (lazySuccess === true || lazySuccess === false) {
      loadedResultSuccess.value = { ...loadedResultSuccess.value, [callId]: lazySuccess };
    }
  } catch {
    /* keep placeholder, never block card expand */
  } finally {
    const next = { ...pendingToolFetch.value };
    delete next[callId];
    pendingToolFetch.value = next;
  }
}

// 折叠缓存按“展开期 + 关闭后 3 秒宽限”失效（TTL）：关闭启动 3 秒倒计时，3 秒内重开复用缓存；
// 超 3 秒清空过程缓存，下次展开重拉。后端无状态，无需失效逻辑。本组件选用 TTL，与标脏二选一。
let collapseTimer: ReturnType<typeof setTimeout> | null = null;
function clearCollapseTimer(): void {
  if (collapseTimer) {
    clearTimeout(collapseTimer);
    collapseTimer = null;
  }
}
function clearProcessCache(): void {
  blockMap.value = {};
  blockOrder.value = [];
  missing.value = [];
  loadedResultText.value = {};
  loadedResultSuccess.value = {};
  pendingToolFetch.value = {};
  loadedOnce = false;
}
async function toggle(): Promise<void> {
  expanded.value = !expanded.value;
  try {
    setTurnExpanded(props.turn.turnId, expanded.value);
  } catch {
    /* quota counter never blocks */
  }
  emit('expand-change', props.turn.turnId, expanded.value);
  if (expanded.value) {
    clearCollapseTimer();
    if (!loadedOnce) await reload();
    return;
  }
  clearCollapseTimer();
  collapseTimer = setTimeout(clearProcessCache, 3000);
}

async function reload(): Promise<void> {
  if (props.turn.kind === 'compact') return; // P007：桩无过程块，不请求内容
  loading.value = true;
  loadError.value = '';
  try {
    const ids = await ws.getTurnBlockIds(props.turn.turnId);
    if (!ids || ids.length === 0) {
      blockMap.value = {};
      blockOrder.value = [];
      missing.value = [];
      loadedOnce = true;
      return;
    }
    const { items, missing: miss } = await ws.getBlockContents(ids);
    const ordered = ids.filter((id) => items[id]);
    blockMap.value = items;
    blockOrder.value = ordered;
    missing.value = miss || [];
    loadedOnce = true;
  } catch (e) {
    loadError.value = '过程块加载失败。';
  } finally {
    loading.value = false;
  }
}

const hasFinalBlock = computed(() => !!(props.turn.finalBlockId || '').trim());
const finalCacheKey = computed(() => (props.turn.finalBlockId || '').trim());
const finalMarkdown = ref('');
const finalLoading = ref(false);
const finalError = ref('');
const finalMissing = ref(false);
/** 每次 reload / 种子切换递增；过期响应一律丢弃，不覆盖当前正文。 */
let finalRequestVersion = 0;
/** 工作区+会话+轮+正文块：组件复用时的第二道防线，防止串轮覆写。 */
function currentFinalContextKey(): string {
  return [
    String(ws.activeWorkspaceId || ''),
    String(ws.activeSessionId || ''),
    String(props.turn.turnId || ''),
    String(props.turn.finalBlockId || ''),
  ].join('|');
}
/** 区分「首帧本就无种子」与「曾有种子被撤销」：只有后者需要回读落盘。 */
const hadSeed = ref(false);

function resetFinal(): void {
  finalMarkdown.value = '';
  finalLoading.value = false;
  finalError.value = '';
  finalMissing.value = false;
  hadSeed.value = false;
}

function seedMarkdown(): string {
  return String(props.initialMarkdown || '');
}

/** 播种只作首帧过渡；不清空任何已有值之外的内容，版本号由调用方作废在途请求。 */
function applySeed(seeded: string): void {
  finalMarkdown.value = seeded;
  finalLoading.value = false;
  finalError.value = '';
  finalMissing.value = false;
  hadSeed.value = true;
}

async function reloadFinal(): Promise<void> {
  if (props.turn.kind === 'compact') return; // 压缩桩无正文块，不请求内容
  const version = ++finalRequestVersion;
  const context = currentFinalContextKey();

  const seeded = seedMarkdown();
  if (seeded) {
    applySeed(seeded);
    return;
  }
  const fid = (props.turn.finalBlockId || '').trim();
  if (!fid) {
    resetFinal();
    return;
  }
  // 已有正文时后台对账：不清空、不显示加载态，避免二次跳变。
  finalLoading.value = !finalMarkdown.value;
  finalError.value = '';
  finalMissing.value = false;
  try {
    const { items } = await ws.getBlockContents([fid]);
    if (version !== finalRequestVersion || context !== currentFinalContextKey()) return;
    const hit = items[fid];
    if (hit) {
      finalMarkdown.value = String(hit.markdown || '');
      finalMissing.value = false;
    } else {
      finalMarkdown.value = '';
      finalMissing.value = true;
    }
  } catch {
    if (version !== finalRequestVersion) return;
    finalError.value = '正文加载失败。';
    // 保留当前 markdown，仅显示非阻塞重试，绝不回退到加载态/preview。
  } finally {
    if (version === finalRequestVersion) finalLoading.value = false;
  }
}

watch(
  () => props.turn.turnId,
  () => {
    clearCollapseTimer();
    ++finalRequestVersion;
    loadedOnce = false;
    blockMap.value = {};
    blockOrder.value = [];
    missing.value = [];
    loadedResultText.value = {};
    loadedResultSuccess.value = {};
    pendingToolFetch.value = {};
    resetFinal();
    if (expanded.value) void reload();
    else void reloadFinal();
  }
);

watch(
  () => props.turn.finalBlockId,
  () => {
    ++finalRequestVersion;
    resetFinal();
    void reloadFinal();
  }
);

// 交接种子到达时同步落位：稳态盒在 reloadNow 时已挂载，交接窗稍后才置位，
// 必须在换手前把全文 markdown 铺好，避免首帧出现「全文加载中…/finalPreview」。
watch(
  () => props.initialMarkdown,
  (value) => {
    const seeded = String(value || '');
    if (seeded) {
      ++finalRequestVersion; // 作废在途落盘请求
      applySeed(seeded);
      return;
    }
    if (hadSeed.value) {
      hadSeed.value = false;
      void reloadFinal(); // 撤销即回读落盘正文，期间保留当前 markdown
    }
  }
);
onMounted(() => {
  void reloadFinal();
});
onUnmounted(() => {
  ++finalRequestVersion; // 丢弃在途响应
  clearCollapseTimer();
});

defineExpose({
  /** 正文是否仍在异步加载中。 */
  isFinalLoading: computed(() => finalLoading.value),
  /** 已就绪：非加载中，且（有全文 / 已确认缺失 / 加载失败已落定错误态 / 本就无正文块）。 */
  isFinalReady: computed(
    () => !finalLoading.value && (!!finalMarkdown.value || !!finalMissing.value || !!finalError.value || !hasFinalBlock.value)
  ),
  hasFinalBlock,
  finalMarkdown: computed(() => finalMarkdown.value),
  reloadFinal,
});
</script>

<style scoped>
.timeline-turn {
  display: flex;
  flex-direction: column;
  content-visibility: auto;
  contain-intrinsic-size: auto 240px;
}
.turn-user-slot {
  order: 1;
}
.turn-process-slot {
  order: 2;
}
.turn-earlier-slot {
  order: 3;
}
.turn-final-slot {
  order: 4;
}
.timeline-process-placeholder {
  min-height: 8px;
  content-visibility: auto;
  contain-intrinsic-size: auto 8px;
}
.timeline-process-body {
  content-visibility: auto;
  contain-intrinsic-size: auto 120px;
}
/* 加载期占位，就绪后该行被全文替换、占位自然消失，不留白。 */
.final-loading-skeleton {
  min-height: 120px;
}
</style>
