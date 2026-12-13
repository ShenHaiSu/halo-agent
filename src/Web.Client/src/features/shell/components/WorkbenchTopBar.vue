<template>
  <header
    class="h-[40px] shrink-0 px-3 border-b border-subtle bg-sidebar flex items-center justify-between select-none"
    data-testid="workbench-top-bar"
  >
    <!-- 左侧：会话路径（工作区名由侧边栏明文展示，顶栏不再堆叠，避免挤压右侧） -->
    <div class="flex items-center gap-2 flex-1 min-w-0 overflow-hidden">
      <div class="flex items-center gap-1.5 text-xs text-primary font-medium min-w-0 flex-1 overflow-hidden">
        <button
          class="truncate max-w-[200px] shrink-0"
          :class="{ link: subStore.mode === 'sub' }"
          :title="activeSession?.title"
          @click="onCrumbMain"
        >
          {{ activeSession?.title || '未选择会话' }}
        </button>
        <template v-if="subStore.mode === 'sub'">
          <span class="text-secondary/60 shrink-0">/</span>
          <n-dropdown :options="subOptions" trigger="click" data-testid="topbar-sub-dropdown" @select="onSelectSub">
            <span data-testid="topbar-sub-crumb" class="truncate max-w-[260px] cursor-pointer text-accent" :title="subCrumbTitle"
              >{{ subStore.activeSubLabel }}({{ subStore.shortId }}) ▾</span
            >
          </n-dropdown>
        </template>
      </div>
    </div>

    <!-- 右侧：主会话=模型+预算；子会话=专注模式（状态胶囊+返回，模型/预算在子会话无意义故隐藏） -->
    <div class="flex items-center gap-2.5 shrink-0 ml-2">
      <template v-if="subStore.mode === 'sub'">
        <n-tag size="small" :type="subStatusType" :bordered="false" data-testid="topbar-sub-status" :title="subStatusTitle">
          {{ subStatusText }}
        </n-tag>
        <span v-if="subTokenText" class="font-mono text-[11px] text-secondary tabular-nums whitespace-nowrap" :title="subTokenText">
          {{ subTokenText }}
        </span>
        <n-button size="tiny" data-testid="topbar-back-main" @click="onBackMain">← 返回主会话</n-button>
      </template>
      <template v-else>
        <!-- 1. 模型与协议选择器 (NSelect 带 CHAT/RESP 徽标) -->
        <div class="w-[280px]">
          <n-select
            :value="selectedModelKey"
            size="small"
            :options="groupedModelOptions"
            :render-label="renderModelOptionLabel"
            :menu-props="{ style: { width: '420px' } }"
            placeholder="选择推理模型与协议"
            data-testid="topbar-model-select"
            @update:value="handleSelectModel"
          />
        </div>

        <!-- 2. 上下文预算水位仪 (Context Quota Meter) -->
        <n-popover trigger="hover" placement="bottom-end" style="width: 420px; padding: 0">
          <template #trigger>
            <div
              class="flex items-center gap-2 px-2.5 py-1 rounded bg-surface hover:bg-elevated border border-subtle transition-colors cursor-pointer text-xs"
              data-testid="context-quota-meter-badge"
            >
              <span
                v-if="budgetWarnText"
                data-testid="budget-warn-badge"
                class="text-amber-500 font-bold"
                :title="budgetWarnText"
                @click.stop="onBudgetWarnClick"
                >⚠</span
              >
              <n-progress
                type="circle"
                :percentage="progressPercentage"
                :stroke-width="12"
                :color="statusColor"
                :show-indicator="false"
                :title="`${usagePercentage}% 已用`"
                style="width: 16px; height: 16px; flex-shrink: 0"
              />
              <span class="font-mono text-[11px] font-medium tabular-nums" :class="statusTextColor">
                {{ usedDisplay }} / {{ formatTokens(totalTokens) }}
                <span class="opacity-80">({{ percentDisplay }})</span>
              </span>
            </div>
          </template>

          <!-- 悬停详情卡片 -->
          <div class="p-3 space-y-3">
            <div class="flex items-center justify-between border-b border-subtle pb-2">
              <span class="text-xs font-semibold text-primary flex items-center gap-1.5">
                <Layers class="w-3.5 h-3.5 text-accent" />
                <span>上下文预算监控 (Context Budget)</span>
              </span>
              <n-tag size="tiny" :type="usageTagType" :bordered="false" class="font-mono"> {{ percentDisplay }} 已用 </n-tag>
            </div>

            <!-- 水位进度条 -->
            <div class="space-y-1">
              <n-progress type="line" :percentage="progressPercentage" :color="statusColor" :height="8" :show-indicator="false" />
              <div class="flex items-center justify-between text-[10px] text-secondary font-mono">
                <span>0</span>
                <span>安全上限: {{ formatTokens(totalTokens) }}</span>
              </div>
            </div>

            <!-- 指标详情条目 -->
            <div class="space-y-1.5 text-xs bg-surface/60 rounded p-2 border border-subtle/50 font-mono text-[11px]">
              <div class="flex items-center justify-between">
                <span class="text-secondary">已用上下文 (Used)</span>
                <span class="text-primary font-medium">{{ usedDisplayLong }}</span>
              </div>
              <div class="flex items-center justify-between gap-3">
                <span class="text-secondary shrink-0">计费累计 in/out/Σ</span>
                <span class="text-primary font-medium whitespace-nowrap">{{ billedDisplay }}</span>
              </div>
              <div class="flex items-center justify-between" :title="hitRateTitle">
                <span class="text-secondary">命中率 cache/input</span>
                <span class="font-medium" :class="hitRateIsPredicted ? 'text-secondary' : 'text-primary'">{{ hitRateDisplay }}</span>
              </div>
              <div class="flex items-center justify-between">
                <span class="text-secondary">最大输出预留 (Reserve)</span>
                <span class="text-secondary">{{ maxOutputTokens.toLocaleString() }} tokens</span>
              </div>
              <div class="flex items-center justify-between">
                <span class="text-secondary">安全缓冲区 (Safety)</span>
                <span class="text-secondary">{{ safetyBuffer.toLocaleString() }} tokens</span>
              </div>
              <div class="flex items-center justify-between border-t border-subtle/40 pt-1">
                <span class="text-secondary">剩余安全可用 (Available)</span>
                <span class="text-success font-medium">{{ availableTokens.toLocaleString() }} tokens</span>
              </div>
            </div>

            <!-- 会话与协议路由审计 -->
            <div class="space-y-1 text-[11px] pt-1">
              <div class="flex items-center justify-between">
                <span class="text-secondary">当前会话 Hash:</span>
                <div class="flex items-center gap-1">
                  <span class="font-mono text-primary font-medium">{{ activeSession?.sessionHash || '-' }}</span>
                  <n-button v-if="activeSession?.sessionHash" quaternary circle size="tiny" title="复制 Hash" @click="copySessionHash">
                    <template #icon>
                      <Copy class="w-3 h-3" />
                    </template>
                  </n-button>
                </div>
              </div>

              <div class="flex items-center justify-between">
                <span class="text-secondary">前缀算法：稳定前缀 · 高92%/低70%块淘汰</span>
              </div>
              <div class="flex items-center justify-between pt-1">
                <n-button
                  size="tiny"
                  :disabled="isCompacting"
                  :loading="isCompacting"
                  data-testid="compact-session-btn"
                  @click="handleCompact"
                >
                  {{ isCompacting ? '压缩中…不可中断' : '压缩上下文 (/compact)' }}
                </n-button>
              </div>

              <div class="flex items-center justify-between">
                <span class="text-secondary">推理协议标识:</span>
                <n-tag size="tiny" :type="activeModel?.protocol === 'resp' ? 'warning' : 'info'" :bordered="false" class="font-mono">
                  {{ activeModel?.protocol === 'resp' ? 'RESP (Responses API)' : 'CHAT (Chat Completions)' }}
                </n-tag>
              </div>
            </div>
          </div>
        </n-popover>
      </template>

      <!-- need22-P2 F4：非当前会话问询 badge（红点+计数，点击跳回归属会话） -->
      <n-badge v-if="askBadgeCount > 0" :value="askBadgeCount" :max="9" data-testid="ask-pending-badge" @click="onJumpToAsk">
        <n-button quaternary size="small" class="!px-2" title="有会话在等待你的回答，点击跳回">
          <template #icon>
            <span class="relative inline-flex">
              <MessageCircleQuestion class="w-4 h-4 text-rose-500" />
              <span class="absolute -top-0.5 -right-0.5 w-2 h-2 rounded-full bg-rose-500 border border-white" />
            </span>
          </template>
        </n-button>
      </n-badge>

      <!-- 3. 主题切换 -->
      <n-button quaternary size="small" class="!px-2" title="切换暗黑/浅色主题" @click="appearanceStore.toggleTheme()">
        <template #icon>
          <Sun v-if="appearanceStore.themeMode === 'dark'" class="w-4 h-4" />
          <Moon v-else class="w-4 h-4" />
        </template>
      </n-button>

      <!-- 4. 设置中心入口 -->
      <n-button type="primary" size="small" data-testid="open-settings-btn" @click="emit('openSettings')">
        <template #icon>
          <Settings class="w-3.5 h-3.5" />
        </template>
        设置
      </n-button>
    </div>
  </header>
</template>

<script setup lang="ts">
import { computed, h, type VNode } from 'vue';
import { storeToRefs } from 'pinia';
import { useMessage, NTag } from 'naive-ui';
import { Layers, Copy, Settings, Sun, Moon, MessageCircleQuestion } from 'lucide-vue-next';
import { useAppearanceStore } from '@/stores/appearanceStore';
import { useConfigStore } from '@/stores/configStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useAgentTurn } from '@features/agent/stores/useAgentTurn';
import { useAgentTelemetry } from '@features/agent/stores/useAgentTelemetry';
import { useAskUserStore } from '@/stores/askUserStore';
import { useSubSessionStore } from '@/stores/subSessionStore';
import type { ModelConfig } from '@shared/bridge/hostBridge';

const emit = defineEmits<{
  (e: 'openSettings'): void;
}>();
const message = useMessage();
const appearanceStore = useAppearanceStore();
const configStore = useConfigStore();
const workspaceStore = useWorkspaceStore();
const agentTurn = useAgentTurn();
const agentTelemetry = useAgentTelemetry();
const subStore = useSubSessionStore();
const { activeSession, budgetStatus, budgetError } = storeToRefs(workspaceStore);

// 子会话专注模式：状态胶囊（detail 优先，列表 subStatus 兜底）
const subRawStatus = computed(() => {
  const d = String(subStore.detail?.status || '').toLowerCase();
  if (d) return d;
  const hit = subStore.subs.find((s) => s.id === subStore.activeSubId);
  return String(hit?.subStatus || 'unknown').toLowerCase();
});
const subStatusText = computed(() => {
  switch (subRawStatus.value) {
    case 'running':
      return '子会话运行中';
    case 'pending':
      return '子会话排队中';
    case 'succeeded':
      return '子会话已完成';
    case 'failed':
      return '子会话失败';
    case 'cancelled':
      return '子会话已取消';
    case 'truncated':
      return '子会话截断停止';
    default:
      return '子会话';
  }
});
const subStatusType = computed<'info' | 'warning' | 'success' | 'error' | 'default'>(() => {
  switch (subRawStatus.value) {
    case 'running':
      return 'info';
    case 'pending':
    case 'truncated':
      return 'warning';
    case 'succeeded':
      return 'success';
    case 'failed':
      return 'error';
    default:
      return 'default';
  }
});
const subStatusTitle = computed(() => {
  const d = subStore.detail;
  const bits = [`status=${d?.status || subRawStatus.value}`, `label=${d?.label || subStore.activeSubLabel || '-'}`];
  if (d?.errorMessage) bits.push(`原因:${d.errorMessage}`);
  return bits.join(' · ');
});
const subTokenText = computed(() => {
  const d = subStore.detail;
  if (!d) return '';
  return `IN ${d.inputTokens} / OUT ${d.outputTokens}`;
});
const subCrumbTitle = computed(() => `${subStore.activeSubLabel} (${subStore.shortId})`);
// need22-P3 G6：budget/refreshAll 失败顶栏⚠角标（统一 {code,message}，点击重试）
const budgetWarnText = computed(() => {
  const b = budgetError.value;
  if (b) return `预算刷新失败 [${b.code}]：${b.message}（点击重试）`;
  return '';
});
function onBudgetWarnClick(): void {
  try {
    void workspaceStore.refreshBudget();
  } catch (e) {
    console.warn('[topbar] budget retry failed:', e);
  }
}
const { providersDoc, activeProvider, activeModel } = storeToRefs(configStore);
const subOptions = computed(() =>
  subStore.subs.map((s) => ({ label: `${(s.subLabel || s.title || '').slice(0, 12)}(${String(s.id).slice(-6)})`, key: s.id }))
);
function onBackMain() {
  subStore.exitSub();
}
function onCrumbMain() {
  if (subStore.mode === 'sub') subStore.exitSub();
}
function onSelectSub(key: string) {
  const wsId = workspaceStore.activeWorkspaceId || '';
  const parent = workspaceStore.activeSessionId || '';
  if (wsId && parent && key) void subStore.enterSub(wsId, parent, key);
}

function formatTokens(count: number): string {
  if (count >= 1000) {
    return `${(count / 1000).toFixed(0)}K`;
  }
  return `${count}`;
}

const totalTokens = computed(() => budgetStatus.value?.totalContextTokens || activeModel.value?.maxContextTokens || 128000);
const maxOutputTokens = computed(() => budgetStatus.value?.maxOutputTokens || activeModel.value?.maxOutputTokens || 4096);
const safetyBuffer = computed(() => budgetStatus.value?.safetyBuffer || 1024);
const usedTokens = computed(() => budgetStatus.value?.usedInputTokens || 0);
// P007：占用基线（exact | compact-estimate | estimated，缺省 exact）。
const occupancyBaseline = computed(() => String(budgetStatus.value?.occupancyBaseline || 'exact'));
const isCompactEstimate = computed(() => occupancyBaseline.value === 'compact-estimate');
// need05-01：占用态：unknown 画 ?（灰色），绝不画 0% 误导；空会话 known+0% 画蓝色 0%
const occupancyState = computed(() => budgetStatus.value?.occupancyState || 'known');
const lastPromptTokens = computed(() => budgetStatus.value?.lastPromptTokens ?? null);
const isUnknown = computed(() => {
  // P007：压缩暂存态优先短路（否则 lastPromptTokens===null 会被误判成 unknown 显示 '?'）
  if (isCompactEstimate.value) return false;
  if (usedTokens.value === 0 && occupancyState.value === 'known') return false; // 空会话
  return occupancyState.value === 'unknown' || lastPromptTokens.value === null;
});
const liveEst = computed(() => agentTelemetry.telemetry.liveEst || 0);
const usedDisplay = computed(() => {
  if (isUnknown.value) return '?';
  const base = formatTokens(usedTokens.value);
  // P007：暂存态加 ~ 前缀（~109K），配色沿用既有阈值
  if (isCompactEstimate.value) return `~${base}`;
  return liveEst.value > 0 ? `${base}≈+${formatTokens(liveEst.value)}` : base; // need05-01：流式中 ≈ 估算
});
const usedDisplayLong = computed(() => {
  if (isUnknown.value) return '占用未知 (?)';
  const base = `${usedTokens.value.toLocaleString()} tokens`;
  // P007：暂存态说明行；下一轮 usage 到账后自动校准
  if (isCompactEstimate.value) return `${base}（压缩后估算：摘要 + 其后消息估算；下一轮 usage 到账后自动校准）`;
  return liveEst.value > 0 ? `${base} ≈+${liveEst.value.toLocaleString()}` : base;
});
const percentDisplay = computed(() =>
  isUnknown.value ? '?' : isCompactEstimate.value ? `~${usagePercentage.value}%` : `${usagePercentage.value}%`
);
const progressPercentage = computed(() => (isUnknown.value ? 0 : usagePercentage.value));
// need05-01：悬停卡计费累计与命中率
// 计费单位强制为 K（千）/ M（百万），最多两位小数，避免横向过长换行
function formatCompact(count: number): string {
  const abs = Math.abs(count);
  const trim = (v: number): string => {
    const s = v.toFixed(2);
    return s.includes('.') ? s.replace(/0+$/, '').replace(/\.$/, '') : s;
  };
  if (abs >= 1000000) return `${trim(count / 1000000)}M`;
  return `${trim(count / 1000)}K`;
}
const billedDisplay = computed(() => {
  const p = budgetStatus.value?.billedPromptTokens;
  const c = budgetStatus.value?.billedCompletionTokens;
  if (p === undefined || p === null || c === undefined || c === null) return '-';
  return `${formatCompact(p)} / ${formatCompact(c)} / ${formatCompact(p + c)}`;
});
const hitRateIsPredicted = computed(() => {
  const r = budgetStatus.value?.cacheHitRate;
  if (r !== undefined && r !== null) return false;
  const p = budgetStatus.value?.predictedCacheHitRate;
  return p !== undefined && p !== null;
});
const hitRateDisplay = computed(() => {
  const r = budgetStatus.value?.cacheHitRate;
  if (r !== undefined && r !== null) return `${Math.round(r * 100)}%`;
  // need05-06：无实测时用本地预测灰色 ~ 显示，绝不画 0% 误导
  const p = budgetStatus.value?.predictedCacheHitRate;
  if (p === undefined || p === null) return '-';
  return `~${Math.round(p * 100)}%·预估`;
});
const hitRateTitle = computed(() => {
  const div = budgetStatus.value?.prefixDivergenceBlock || '-';
  const pc = budgetStatus.value?.predictedCachedTokens;
  if (hitRateIsPredicted.value)
    return `本地预估（非账单口径）：断裂块 ${div}，预期命中 ~${pc ?? '?'} tokens；收到后端 usage 后自动校准为实测值`;
  return `实测命中率（后端 usage 口径）：断裂块 ${div}`;
});
// need05-03：压缩忙态（压缩中不可取消，按钮置灰）
const isCompacting = computed(() => {
  const sid = activeSession.value?.id || '';
  if (!sid) return false;
  try {
    return agentTurn.isCompacting(sid);
  } catch {
    return false;
  }
});
async function handleCompact(): Promise<void> {
  const sid = activeSession.value?.id || '';
  if (!sid || isCompacting.value) return;
  const ok = await workspaceStore.compactSession(sid);
  if (!ok) message.warning('压缩启动失败，请稍后重试');
}
const availableTokens = computed(
  () =>
    budgetStatus.value?.availableInputTokens ||
    Math.max(0, totalTokens.value - maxOutputTokens.value - safetyBuffer.value - usedTokens.value)
);

const usagePercentage = computed(() => {
  if (budgetStatus.value?.usagePercentage !== undefined) {
    return Math.min(100, Math.max(0, budgetStatus.value.usagePercentage));
  }
  // need04-05：分母统一 maxContext（total），与后端 CalculateBudgetStatus 同公式
  const ratio = usedTokens.value / Math.max(1, totalTokens.value);
  return Math.min(100, Math.round(ratio * 1000) / 10);
});

const statusColor = computed(() => {
  if (isUnknown.value) return '#6b7280'; // need05-01：未知灰色
  if (usagePercentage.value > 90) return '#f43f5e'; // red
  if (usagePercentage.value >= 70) return '#f59e0b'; // yellow
  return '#3b82f6'; // blue
});

const statusTextColor = computed(() => {
  if (isUnknown.value) return 'text-secondary';
  if (usagePercentage.value > 90) return 'text-red-500';
  if (usagePercentage.value >= 70) return 'text-amber-500';
  return 'text-primary';
});

const usageTagType = computed<'success' | 'warning' | 'error' | 'default'>(() => {
  if (isUnknown.value) return 'default';
  if (usagePercentage.value > 90) return 'error';
  if (usagePercentage.value >= 70) return 'warning';
  return 'success';
});

const selectedModelKey = computed(() => {
  if (!activeProvider.value || !activeModel.value) return '';
  return `${activeProvider.value.id}::${activeModel.value.id}`;
});

const groupedModelOptions = computed(() => {
  return providersDoc.value.providers
    .filter((p) => p.enabled)
    .map((p) => ({
      type: 'group',
      label: p.name,
      key: `grp_${p.id}`,
      children: p.models.map((m) => ({
        label: m.displayName || m.id,
        value: `${p.id}::${m.id}`,
        model: m,
      })),
    }));
});

function renderModelOptionLabel(option: any): VNode {
  const model: ModelConfig | undefined = option.model;
  if (!model) {
    return h('span', null, option.label);
  }

  const isResp = model.protocol === 'resp';
  const maxCtx = formatCompactTokens(model.maxContextTokens);
  const maxOut = formatCompactTokens(model.maxOutputTokens);

  return h('div', { class: 'flex items-center justify-between w-full gap-2' }, [
    h('span', { class: 'truncate font-medium' }, option.label),
    h('div', { class: 'flex items-center gap-1 shrink-0' }, [
      h(
        NTag,
        {
          size: 'tiny',
          bordered: false,
          type: isResp ? 'warning' : 'info',
          class: 'font-mono topbar-proto-tag',
        },
        () => (isResp ? 'RESP' : 'CHAT')
      ),
      h('span', { class: 'text-[10px] text-secondary font-mono' }, `${maxCtx}/${maxOut}`),
    ]),
  ]);
}

/** token 紧凑展示：≥1M 显示 x.xM（如 1M、1.5M），≥1K 显示 xK（如 128K、66K），否则原值。 */
function formatCompactTokens(n: number | null | undefined): string {
  const v = Number(n ?? 0);
  if (!Number.isFinite(v) || v <= 0) return '0';
  if (v >= 1_000_000) {
    const m = v / 1_000_000;
    return `${Number.isInteger(m) ? m : m.toFixed(1)}M`;
  }
  if (v >= 1000) {
    const k = Math.round(v / 1000);
    return `${k}K`;
  }
  return String(Math.round(v));
}

async function handleSelectModel(value: string): Promise<void> {
  const [providerId, modelId] = value.split('::');
  if (providerId && modelId) {
    await configStore.setActiveModel(providerId, modelId);
    await workspaceStore.refreshBudget();
    message.success(`已切换模型: ${modelId}`);
  }
}

// need22-P2 F4：后台问询 badge（非当前会话 pending 计数；点击跳回第一个归属会话）
const askUserStore = useAskUserStore();
const askBadgeCount = computed(() => {
  try {
    const cur = workspaceStore.activeSessionId || '';
    return askUserStore.foreignPendings(cur).length;
  } catch {
    return 0;
  }
});
async function onJumpToAsk(): Promise<void> {
  try {
    const cur = workspaceStore.activeSessionId || '';
    const foreign = askUserStore.foreignPendings(cur);
    const target = foreign[0]?.sessionId || askUserStore.modalSessionId || '';
    if (!target) return;
    if (target !== cur) await workspaceStore.selectSession(target);
    askUserStore.openModal(target);
  } catch {
    /* ignore */
  }
}

async function copySessionHash(): Promise<void> {
  if (activeSession.value?.sessionHash) {
    try {
      await navigator.clipboard.writeText(activeSession.value.sessionHash);
      message.success(`已复制 Session Hash: ${activeSession.value.sessionHash}`);
    } catch {
      message.info(`Session Hash: ${activeSession.value.sessionHash}`);
    }
  }
}
</script>

<style scoped>
/* 模型选择器协议徽标紧凑态：保留 RESP/CHAT 文字，压 padding 与字号，给长模型名让位 */
.topbar-proto-tag {
  font-size: 8px;
  line-height: 14px;
  padding: 0 3px;
  height: 16px;
}
</style>
