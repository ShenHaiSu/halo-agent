<template>
  <div class="space-y-4 min-w-0 max-w-full overflow-x-hidden" data-testid="agent-behavior-tab">
    <!-- 状态与操作：顶栏收进首卡，不再 sticky -->
    <n-card title="状态与操作" size="small" data-testid="agent-card-status">
      <n-space justify="space-between" align="center" :wrap="true">
        <n-tag :type="agentStore.dirty ? 'warning' : 'success'" :bordered="false" aria-live="polite">
          {{ agentStore.dirty ? `尚未保存（${agentStore.dirtyFields.length} 项）` : '已保存' }}
        </n-tag>
        <n-space align="center" size="small" :wrap="true">
          <n-button size="small" data-testid="agent-discard" :disabled="!agentStore.dirty || agentStore.saving" @click="onDiscard">
            放弃更改
          </n-button>
          <n-button size="small" data-testid="agent-reset-all" :disabled="agentStore.saving" @click="onResetAll"> 恢复全部默认 </n-button>
          <n-button
            type="primary"
            size="small"
            title="生效范围：全局 config/agent.json，保存后下一轮对话起生效"
            data-testid="agent-save"
            :loading="agentStore.saving"
            :disabled="!agentStore.dirty || agentStore.saving"
            @click="onSave"
          >
            保存
          </n-button>
        </n-space>
      </n-space>

      <n-alert
        v-if="validationMessage"
        type="error"
        :show-icon="true"
        closable
        class="mt-3"
        data-testid="agent-validation-alert"
        @close="validationMessage = ''"
      >
        {{ validationMessage }}
      </n-alert>

      <n-alert v-if="agentStore.externalChangePending" type="warning" :show-icon="true" class="mt-3">
        <template #default>
          <div>配置已在外部更改。请先保存或放弃当前修改，再重新加载。</div>
          <n-space size="small" :wrap="true" class="mt-2">
            <n-button size="tiny" @click="onDiscard">放弃当前修改并加载外部配置</n-button>
            <n-button size="tiny" @click="onKeepLocal">保留当前修改，暂不加载</n-button>
          </n-space>
        </template>
      </n-alert>
    </n-card>

    <n-card title="命令执行超时" size="small" data-testid="agent-card-timeout">
      <template #header-extra>
        <n-space align="center" size="small" :wrap="false">
          <n-tag v-if="isCardDirty('timeout')" size="small" type="warning" :bordered="false" data-testid="agent-card-dirty-timeout">
            未保存
          </n-tag>
          <n-button
            size="tiny"
            quaternary
            :loading="resettingCard === 'timeout'"
            :disabled="agentStore.saving || resettingCard !== null"
            @click="onResetCard('timeout')"
            >恢复本卡默认</n-button
          >
        </n-space>
      </template>
      <AgentTimeoutCard
        v-if="agentStore.config"
        :cfg="agentStore.config"
        :dirty-fields="agentStore.dirtyFields"
        @update="onNum"
        @reset="onResetField"
      />
    </n-card>

    <n-card title="工具轮次与单轮时限" size="small" data-testid="agent-card-iterations">
      <template #header-extra>
        <n-space align="center" size="small" :wrap="false">
          <n-tag v-if="isCardDirty('iterations')" size="small" type="warning" :bordered="false" data-testid="agent-card-dirty-iterations">
            未保存
          </n-tag>
          <n-button
            size="tiny"
            quaternary
            :loading="resettingCard === 'iterations'"
            :disabled="agentStore.saving || resettingCard !== null"
            @click="onResetCard('iterations')"
            >恢复本卡默认</n-button
          >
        </n-space>
      </template>
      <AgentIterationsCard
        v-if="agentStore.config"
        :cfg="agentStore.config"
        :dirty-fields="agentStore.dirtyFields"
        @update="onNum"
        @reset="onResetField"
      />
    </n-card>

    <n-card title="子代理配置" size="small" data-testid="agent-card-subagents">
      <template #header-extra>
        <n-space align="center" size="small" :wrap="false">
          <n-tag v-if="isCardDirty('subagents')" size="small" type="warning" :bordered="false" data-testid="agent-card-dirty-subagents">
            未保存
          </n-tag>
          <n-button
            size="tiny"
            quaternary
            :loading="resettingCard === 'subagents'"
            :disabled="agentStore.saving || resettingCard !== null"
            @click="onResetCard('subagents')"
            >恢复本卡默认</n-button
          >
        </n-space>
      </template>
      <SubAgentConfigCard
        v-if="agentStore.config"
        :cfg="agentStore.config"
        :dirty-fields="agentStore.dirtyFields"
        @bool="onBool"
        @num="onSubNum"
        @reset="onResetField"
      />
    </n-card>

    <n-card title="子运行监控" size="small" data-testid="agent-card-monitor">
      <template #header-extra>
        <n-tag size="small" :bordered="false">{{ subRuntimeRows.length }} 个运行中</n-tag>
      </template>
      <SubRuntimeMonitorCard
        :rows="subRuntimeRows"
        :loading="subRuntimeLoading"
        :policy-text="subPolicyText"
        :rejection="subRejection"
        @refresh="onSubRuntimeRefresh"
        @cancel-tree="onSubCancelTree"
        @open-history="onOpenHistory"
        @view-rejection="onViewRejection"
      />
    </n-card>

    <n-card title="拒绝与自愈记录" size="small" data-testid="agent-card-rejection">
      <template #header-extra>
        <n-tag size="small" :bordered="false">{{ rejectionRows.length }} 条记录</n-tag>
      </template>
      <RejectionLogCard :rows="rejectionRows" />
    </n-card>
  </div>
</template>
<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, ref } from 'vue';
import { useMessage, useDialog } from 'naive-ui';
import { useAgentConfigStore } from '@/stores/agentConfigStore';
import { getHostBridge, type AgentConfigDocument, type SubRuntimeInfo } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSettingsDrawer } from '../composables/useSettingsDrawer';
import AgentTimeoutCard from './agent/cards/AgentTimeoutCard.vue';
import AgentIterationsCard from './agent/cards/AgentIterationsCard.vue';
import SubAgentConfigCard from './agent/cards/SubAgentConfigCard.vue';
import SubRuntimeMonitorCard from './agent/cards/SubRuntimeMonitorCard.vue';
import RejectionLogCard from './agent/cards/RejectionLogCard.vue';
import { clampSubNum, SUB_MAX_ITERATIONS_CONFIRM_THRESHOLD, type SubBoolField, type SubNumField } from './agent/cards/subAgentFields';
import type { SubRejectionRow, SubRuntimeRow } from './agent/cards/subRuntimeTypes';
import { validateAgentBehavior } from './agent/composables/useAgentBehaviorValidation';
import { formatPermissionSummary } from './agent/utils/agentBehaviorFormat';
import { CONFIG_FIELD_CARD, fieldToCard, type AgentBehaviorCardName } from './agent/agentBehaviorTypes';

const message = useMessage();
const dialog = useDialog();
const agentStore = useAgentConfigStore();
const workspaceStore = useWorkspaceStore();
const settingsDrawer = useSettingsDrawer();

const validationMessage = ref('');
const resettingCard = ref<AgentBehaviorCardName | null>(null);
const subRuntimeLoading = ref(false);
const subRuntimeRows = ref<SubRuntimeRow[]>([]);
const subPolicyText = ref('');
const subRejection = ref<SubRejectionRow | null>(null);
const rejectionRows = ref<SubRejectionRow[]>([]);

/** 整卡恢复：后端没有分组别名，必须串行单项 reset，避免原子写回互相覆盖。 */
const CARD_RESET_ALIASES: Record<AgentBehaviorCardName, readonly string[]> = {
  timeout: ['defaultTimeout', 'maxTimeout'],
  iterations: ['iterations', 'turnTimeout'],
  subagents: ['subEnabled', 'subParallel', 'subIterations', 'subPerms'],
  monitor: [],
  rejection: [],
};

type NumericField = 'execDefaultTimeoutMs' | 'execMaxTimeoutMs' | 'maxIterations' | 'turnTimeoutMs';

/** B 方案：5 卡全展开，无折叠；脏态用卡头 n-tag + 行内 feedback 表达。 */
function isCardDirty(name: AgentBehaviorCardName): boolean {
  if (name === 'monitor' || name === 'rejection') return false;
  return agentStore.dirtyFields.some((field) => CONFIG_FIELD_CARD[field] === name);
}

function setConfigField<K extends keyof AgentConfigDocument>(field: K, value: AgentConfigDocument[K]): void {
  const cfg = agentStore.config;
  if (!cfg) return;
  cfg[field] = value;
  agentStore.touchDirty();
}

function onNum(field: NumericField, v: number | null): void {
  setConfigField(field, v ?? 0);
}

function onBool(field: SubBoolField, v: boolean): void {
  setConfigField(field, v);
}

function onSubNum(field: SubNumField, v: number | null): void {
  setConfigField(field, clampSubNum(field, v));
}

/** 把出错卡片滚到可见并把焦点移到控件，不只靠 toast。 */
async function focusAgentField(field: string): Promise<void> {
  const card = fieldToCard(field);
  await nextTick();
  document.querySelector(`[data-testid="agent-card-${card}"]`)?.scrollIntoView?.({ block: 'nearest' });
  const host = document.querySelector<HTMLElement>(`[data-agent-field="${field}"]`);
  if (!host) return;
  const control = host.querySelector<HTMLElement>('input, textarea, button') ?? host;
  control.focus();
  host.scrollIntoView?.({ block: 'nearest' });
}

async function onSave(): Promise<void> {
  const cfg = agentStore.config;
  if (!cfg) return;
  validationMessage.value = '';
  const issues = validateAgentBehavior(cfg);
  if (issues.length > 0) {
    validationMessage.value = issues[0].message;
    await focusAgentField(issues[0].key);
    message.error(issues[0].message);
    return;
  }

  // 前端保存二次确认：子轮次上限超过确认阈值时，保存前二次确认
  if (cfg.subMaxIterations > SUB_MAX_ITERATIONS_CONFIRM_THRESHOLD) {
    const confirmed = await new Promise<boolean>((resolve) => {
      dialog.warning({
        title: '子代理轮次超过建议上限',
        content: `您设置的子代理轮次上限为 ${cfg.subMaxIterations}，超过建议值 ${SUB_MAX_ITERATIONS_CONFIRM_THRESHOLD}，可能导致子代理长时间空转，是否仍然保存？`,
        positiveText: '确认保存',
        negativeText: '取消',
        onPositiveClick: () => resolve(true),
        onNegativeClick: () => resolve(false),
      });
    });
    if (!confirmed) {
      return; // 用户取消，中止保存
    }
  }

  const res = await agentStore.saveConfig();
  if (res.ok) {
    message.success('智能体行为配置已保存，下一轮对话起生效');
    return;
  }
  if (res.code === 'AGENT_VALIDATION' && agentStore.lastError) {
    validationMessage.value = agentStore.lastError.message;
    await focusAgentField(agentStore.lastError.field);
    message.error(agentStore.lastError.message);
    return;
  }
  message.error(res.message || '保存失败');
}

async function onDiscard(): Promise<void> {
  const hadExternalChange = agentStore.externalChangePending;
  agentStore.discardChanges();
  validationMessage.value = '';
  if (hadExternalChange) await agentStore.loadConfig();
}

function onKeepLocal(): void {
  agentStore.externalChangePending = false;
}

function onResetAll(): void {
  dialog.warning({
    title: '恢复全部默认',
    content: '恢复后立即写入本地配置，下一轮对话起生效。确认恢复全部默认？',
    positiveText: '确认恢复',
    negativeText: '取消',
    onPositiveClick: async () => {
      const res = await agentStore.resetAll();
      if (res.ok) message.success('已恢复全部默认');
      else message.error(res.message || '恢复失败');
    },
  });
}

async function onResetCard(card: AgentBehaviorCardName): Promise<void> {
  if (resettingCard.value !== null) return;
  resettingCard.value = card;
  try {
    for (const alias of CARD_RESET_ALIASES[card]) {
      const res = await agentStore.resetField(alias);
      if (!res.ok) {
        message.error(res.message || '恢复失败');
        return;
      }
    }
    validationMessage.value = '';
    message.success('已恢复本卡默认');
  } finally {
    resettingCard.value = null;
  }
}

async function onResetField(field: string): Promise<void> {
  const res = await agentStore.resetField(field);
  if (res.ok) {
    validationMessage.value = '';
    message.success('已恢复本项默认');
  } else {
    message.error(res.message || '恢复失败');
  }
}

async function onSubRuntimeRefresh(): Promise<void> {
  subRuntimeLoading.value = true;
  try {
    const bridge = getHostBridge();
    const wsId = workspaceStore.activeWorkspaceId || '';
    const parentId = workspaceStore.activeSessionId || '';
    if (!wsId || !parentId) {
      subRuntimeRows.value = [];
      rejectionRows.value = [];
      subRejection.value = null;
      subPolicyText.value = '';
      return;
    }
    const res = await bridge.getSubRuntime(wsId, parentId);
    if (!res.ok || !res.data) return;
    const data = res.data as SubRuntimeInfo;
    subRuntimeRows.value = (data.subs || []).map((item) => ({
      subId: String(item.subId),
      shortId: String(item.subId).slice(0, 8),
      label: item.label,
      status: item.status,
      iteration: item.iteration,
      toolCount: item.toolCount,
      lastTool: item.lastTool,
      elapsedMs: item.elapsedMs,
    }));
    const policy = data.policy;
    subPolicyText.value = policy
      ? `快照：${policy.enabled ? '已启用' : '已关闭'} · 并发 ${policy.maxParallel} · 每子 ${policy.maxIterations} 轮 · ${formatPermissionSummary(policy)}`
      : '';
    const list = data.recentRejections?.length ? data.recentRejections : data.lastRejection ? [data.lastRejection] : [];
    rejectionRows.value = list.map((item) => ({ code: item.code, callId: item.callId, atUtc: item.atUtc }));
    subRejection.value = rejectionRows.value.length > 0 ? rejectionRows.value[0] : null;
  } catch (e) {
    console.warn('[agent-behavior] getSubRuntime failed:', e);
  } finally {
    subRuntimeLoading.value = false;
  }
}

function onSubCancelTree(): void {
  dialog.warning({
    title: '掐断整树',
    content: '确认掐断整树？运行中的子代理任务将被取消。',
    positiveText: '确认掐断',
    negativeText: '取消',
    onPositiveClick: async () => {
      const parentId = workspaceStore.activeSessionId || '';
      if (!parentId) return;
      const res = await getHostBridge().cancelAgentTree(parentId);
      if (res.ok) {
        message.success('已发送整树取消指令');
        void onSubRuntimeRefresh();
      } else {
        message.error(res.message || '取消失败');
      }
    },
  });
}

function onViewRejection(): void {
  void nextTick(() => {
    document.querySelector('[data-testid="agent-card-rejection"]')?.scrollIntoView?.({ block: 'nearest' });
  });
}

async function onOpenHistory(subId: string): Promise<void> {
  const wsId = workspaceStore.activeWorkspaceId || '';
  const parentId = workspaceStore.activeSessionId || '';
  const target = (subId || '').trim();
  if (!wsId || !parentId || !target) {
    message.info('当前无可进入的子会话');
    return;
  }
  try {
    const { useSubSessionStore } = await import('@/stores/subSessionStore');
    const store = useSubSessionStore();
    await store.enterSub(wsId, parentId, target);
    message.success('已进入子会话');
    settingsDrawer.close();
  } catch (e) {
    message.error(`进入子会话失败：${String((e as Error)?.message ?? e)}`);
  }
}

let timer: number | null = null;
onMounted(async () => {
  agentStore.watchStorageChange();
  if (!agentStore.config) await agentStore.loadConfig();
  void onSubRuntimeRefresh();
  timer = window.setInterval(() => {
    void onSubRuntimeRefresh();
  }, 5000);
});
onUnmounted(() => {
  if (timer !== null) clearInterval(timer);
});
</script>
