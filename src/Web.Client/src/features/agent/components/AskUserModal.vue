<template>
  <n-modal
    v-model:show="visible"
    :mask-closable="false"
    :close-on-esc="false"
    preset="card"
    :title="modalTitle"
    style="width: 560px; max-width: 94vw"
    data-testid="ask-user-modal"
    @close="handleDismiss"
  >
    <div v-if="displayPending" class="space-y-3">
      <n-steps :current="step" size="small">
        <n-step v-for="(q, i) in displayPending.questions" :key="q.id" :title="`问题${i + 1}`" />
      </n-steps>

      <div
        v-for="(q, i) in displayPending.questions"
        v-show="i === step - 1"
        :key="q.id"
        class="rounded-md border border-subtle bg-surface p-3 space-y-2.5 max-h-[50vh] overflow-y-auto"
      >
        <div class="text-xs font-semibold text-primary">{{ q.question }}</div>

        <!-- 200 轮阈值倒计时 -->
        <div v-if="isSub200IterDecision()" class="text-[11px] text-secondary mb-2">
          剩余 {{ countdownSeconds }} 秒，无人值守将自动选择：中断，总结收尾
        </div>

        <!-- 单选（同值再点可取消；有自定义输入时禁用互斥） -->
        <n-radio-group
          v-if="!q.multiSelect && q.options && q.options.length"
          :value="singleValue(q.id)"
          :disabled="hasCustom(q.id)"
          @update:value="(v: string) => setSingle(q.id, String(v))"
        >
          <div class="space-y-1.5">
            <n-radio
              v-for="(opt, oi) in q.options"
              :key="`${q.id}-${oi}`"
              :value="opt.label"
              :data-testid="`ask-user-option-${q.id}-${oi}`"
              @click="toggleSingle(q.id, opt.label)"
            >
              <span class="text-xs">{{ opt.label }}</span>
              <span v-if="opt.description" class="ml-1.5 text-[11px] text-secondary">{{ opt.description }}</span>
            </n-radio>
          </div>
        </n-radio-group>

        <!-- 多选（有自定义输入时禁用互斥） -->
        <n-checkbox-group
          v-if="q.multiSelect && q.options && q.options.length"
          :value="draftOf(q.id).selected"
          :disabled="hasCustom(q.id)"
          @update:value="(v: Array<string | number>) => setMulti(q.id, v)"
        >
          <div class="space-y-1.5">
            <n-checkbox
              v-for="(opt, oi) in q.options"
              :key="`${q.id}-${oi}`"
              :value="opt.label"
              :data-testid="`ask-user-option-${q.id}-${oi}`"
            >
              <span class="text-xs">{{ opt.label }}</span>
              <span v-if="opt.description" class="ml-1.5 text-[11px] text-secondary">{{ opt.description }}</span>
            </n-checkbox>
          </div>
        </n-checkbox-group>

        <!-- 自定义输入：永远显示（allowCustom 后端字段仅兼容，不再决定显隐） -->
        <div v-if="hasCustom(q.id) && q.options && q.options.length" class="text-[11px] text-secondary">
          已输入自定义答案，选项已互斥清空（清空输入框可恢复选项）
        </div>
        <n-input
          :value="draftOf(q.id).customInput"
          type="textarea"
          :autosize="{ minRows: 2, maxRows: 4 }"
          :placeholder="q.options && q.options.length ? '或手动输入自定义答案…' : '请输入你的回答…'"
          :data-testid="`ask-user-custom-${q.id}`"
          @update:value="(v: string) => setCustom(q.id, v)"
        />

        <div class="flex items-center justify-between">
          <div class="flex items-center gap-2">
            <n-button text tiny :data-testid="`ask-user-skip-${q.id}`" @click="skipQuestion(q.id)"> 跳过此题 </n-button>
            <n-button
              text
              tiny
              :data-testid="`ask-user-clear-${q.id}`"
              :disabled="hasCustom(q.id) || !draftOf(q.id).selected.length"
              @click="clearSingle(q.id)"
            >
              清除选择
            </n-button>
          </div>
          <span v-if="isSkipped(q.id)" class="text-[11px] text-secondary">已跳过（提交时记 skipped）</span>
        </div>
      </div>
    </div>
    <div v-else class="text-xs text-secondary py-2">暂无待回答问题。</div>

    <template #footer>
      <div class="flex items-center justify-between gap-2">
        <span v-if="displayPending" class="text-[11px] text-secondary font-mono" :title="displayPending.sessionId"
          >问询归属会话 …{{ displayPending.sessionId.slice(-6) }}</span
        >
        <span v-else />
        <div class="flex items-center justify-end gap-2">
          <n-button size="small" :disabled="step <= 1" @click="prev">上一步</n-button>
          <n-button v-if="displayPending && step < displayPending.questions.length" size="small" @click="next">下一步</n-button>
          <n-button
            type="primary"
            size="small"
            data-testid="ask-user-submit"
            :loading="submitting"
            :disabled="!displayPending"
            @click="handleSubmit"
          >
            提交回答（{{ answeredCount }}/{{ totalCount }}）
          </n-button>
          <n-button size="small" data-testid="ask-user-dismiss" @click="handleDismiss">稍后回答</n-button>
          <n-button type="error" ghost size="small" data-testid="ask-user-cancel" @click="handleCancel"> 取消整轮 </n-button>
        </div>
      </div>
    </template>
  </n-modal>
</template>

<script setup lang="ts">
import { ref, computed, watch, onMounted, onUnmounted } from 'vue';
import { useMessage } from 'naive-ui';
import { storeToRefs } from 'pinia';
import { getHostBridge, haloEventBus } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useAskUserStore, type AskUserPending } from '@/stores/askUserStore';
const message = useMessage();
const workspaceStore = useWorkspaceStore();
const askUserStore = useAskUserStore();
const { modalVisible, modalSessionId, draftBySession } = storeToRefs(askUserStore);

const step = ref(1);
const submitting = ref(false);

// 子代理 200 轮阈值询问倒计时
const countdownSeconds = ref(30);
let countdownTimer: number | null = null;

function isSub200IterDecision(): boolean {
  const p = displayPending.value;
  return !!p && p.questions.some((q) => q.id === 'sub_200_iter_decision');
}

function startCountdown(): void {
  if (!isSub200IterDecision()) return;
  countdownSeconds.value = 30;
  if (countdownTimer !== null) window.clearInterval(countdownTimer);
  countdownTimer = window.setInterval(() => {
    countdownSeconds.value--;
    if (countdownSeconds.value <= 0) {
      window.clearInterval(countdownTimer!);
      countdownTimer = null;
      void autoSelectDefaultOption();
    }
  }, 1000);
}

function stopCountdown(): void {
  if (countdownTimer !== null) {
    window.clearInterval(countdownTimer);
    countdownTimer = null;
  }
}

function autoSelectDefaultOption(): void {
  const p = displayPending.value;
  if (!p || p.questions.length === 0) return;
  const q = p.questions[0];
  const defaultLabel = typeof q.default === 'string' ? q.default : (q.options?.[1]?.label ?? '');
  if (defaultLabel) {
    setSingle(q.id, defaultLabel);
  }
  void handleSubmit();
}

const activeSessionId = computed(() => workspaceStore.activeSessionId || '');

const pending = computed<AskUserPending | null>(() => {
  const sid = modalSessionId.value;
  if (!sid) return null;
  return askUserStore.getPending(sid);
});

const displayPending = computed<AskUserPending | null>(() => pending.value);

const visible = computed<boolean>({
  get: () => modalVisible.value && !!pending.value,
  set: () => {
    /* 受控：只经 openModal/closeModal 变更，忽略外部直接关闭 */
  },
});

const totalCount = computed(() => displayPending.value?.questions.length || 0);

const modalTitle = computed(() => {
  if (isSub200IterDecision()) return '子代理轮次阈值确认';
  return '需要你的确认';
});

function draftSessionId(): string {
  return displayPending.value?.sessionId || '';
}

function draftOf(qid: string): { selected: string[]; customInput: string } {
  const sid = draftSessionId();
  const bucket = (sid && draftBySession.value[sid]) || {};
  const d = bucket[qid];
  if (d) return d;
  return { selected: [], customInput: '' };
}

function singleValue(qid: string): string | null {
  const s = draftOf(qid).selected;
  return s.length ? s[0] : null;
}

function hasCustom(qid: string): boolean {
  return !!draftOf(qid).customInput.trim();
}

function setSingle(qid: string, v: string): void {
  const sid = draftSessionId();
  if (!sid) return;
  if (hasCustom(qid)) return;
  askUserStore.ensureDraft(sid, displayPending.value?.questions || []);
  const bucket = draftBySession.value[sid];
  if (!bucket[qid]) bucket[qid] = { selected: [], customInput: '' };
  bucket[qid].selected = v ? [v] : [];
}

function toggleSingle(qid: string, label: string): void {
  if (hasCustom(qid)) return;
  if (singleValue(qid) === label) setSingle(qid, '');
}

function clearSingle(qid: string): void {
  if (hasCustom(qid)) return;
  setSingle(qid, '');
}

function setMulti(qid: string, v: Array<string | number>): void {
  const sid = draftSessionId();
  if (!sid) return;
  if (hasCustom(qid)) return;
  askUserStore.ensureDraft(sid, displayPending.value?.questions || []);
  const bucket = draftBySession.value[sid];
  if (!bucket[qid]) bucket[qid] = { selected: [], customInput: '' };
  bucket[qid].selected = (v || []).map((s) => String(s)).filter(Boolean);
}

function setCustom(qid: string, v: string): void {
  const sid = draftSessionId();
  if (!sid) return;
  askUserStore.ensureDraft(sid, displayPending.value?.questions || []);
  const bucket = draftBySession.value[sid];
  if (!bucket[qid]) bucket[qid] = { selected: [], customInput: '' };
  let text = String(v || '');
  if (text.length > 2000) {
    text = text.slice(0, 2000);
    message.warning('自定义答案已截断至 2000 字');
  }
  bucket[qid].customInput = text;
  // 互斥：自定义输入非空即清空选项（单向，不偷删用户打的字；清空输入框可恢复选项）
  if (text.trim()) bucket[qid].selected = [];
}

function skipQuestion(qid: string): void {
  const sid = draftSessionId();
  if (!sid) return;
  askUserStore.ensureDraft(sid, displayPending.value?.questions || []);
  const bucket = draftBySession.value[sid];
  if (!bucket[qid]) bucket[qid] = { selected: [], customInput: '' };
  bucket[qid].selected = [];
  bucket[qid].customInput = '';
}

function isSkipped(qid: string): boolean {
  const d = draftOf(qid);
  return d.selected.filter(Boolean).length === 0 && !d.customInput.trim();
}

const answeredCount = computed(() => {
  if (!displayPending.value) return 0;
  let n = 0;
  for (const q of displayPending.value.questions) {
    if (!isSkipped(q.id)) n++;
  }
  return n;
});

function prev(): void {
  if (step.value > 1) step.value--;
}

function next(): void {
  if (displayPending.value && step.value < displayPending.value.questions.length) step.value++;
}

watch(
  () => displayPending.value?.ticketId,
  () => {
    step.value = 1;
  }
);

watch(
  () => displayPending.value?.sessionId,
  () => {
    step.value = 1;
  }
);

// 切换会话跟随：切到有 pending 的会话自动弹；切走则收起（后台 pending 保留，顶栏 badge 可跳回）
watch(activeSessionId, (sid) => {
  if (!sid) return;
  if (askUserStore.hasPending(sid)) {
    askUserStore.openModal(sid);
  } else if (modalVisible.value) {
    const prevSid = modalSessionId.value || '';
    askUserStore.closeModal();
    haloEventBus.emitLocal('agent:ask-user-dismissed', { sessionId: prevSid });
  }
});

async function handleSubmit(): Promise<void> {
  const p = pending.value;
  if (!p || submitting.value) return;
  submitting.value = true;
  try {
    const answers = p.questions.map((q) => {
      const d = draftOf(q.id);
      const selected = (d.selected || []).filter(Boolean);
      const customInput = String(d.customInput || '')
        .trim()
        .slice(0, 2000);
      const skipped = selected.length === 0 && !customInput;
      return { id: q.id, selected, customInput, skipped };
    });
    const payload = JSON.stringify({ answers });
    const bridge = getHostBridge() as unknown as {
      resolveAskUser?: (
        sessionId: string,
        ticketId: string,
        answersJson: string
      ) => Promise<{ ok: boolean; code?: string; message?: string }>;
    };
    if (typeof bridge.resolveAskUser !== 'function') {
      message.warning('问询提交通道尚未就绪（resolveAskUser 合入中），回答草稿已保留');
      return;
    }
    const res = await bridge.resolveAskUser(p.sessionId, p.ticketId, payload);
    if (!res.ok) {
      if (res.code === 'ASK_TICKET_MISMATCH') {
        message.error('问询票据已过期（ASK_TICKET_MISMATCH），请等待后端重问');
        askUserStore.clearPending(p.sessionId, p.ticketId);
      } else {
        message.error(res.message || '提交回答失败');
      }
      return;
    }
    // 成功：等 agent:ask-user-resolved 事件统一解罩；先本地关闭避免重复提交
    askUserStore.clearPending(p.sessionId, p.ticketId);
    message.success('回答已提交');
  } catch (err) {
    message.error(err instanceof Error ? err.message : '提交回答失败');
  } finally {
    submitting.value = false;
    stopCountdown();
  }
}

function handleDismiss(): void {
  const p = pending.value;
  const sid = p?.sessionId || modalSessionId.value || '';
  stopCountdown();
  askUserStore.closeModal();
  haloEventBus.emitLocal('agent:ask-user-dismissed', { sessionId: sid });
  message.info('问询已收起（稍后可从顶栏红点继续回答），本轮继续等待');
}

async function handleCancel(): Promise<void> {
  const p = pending.value;
  stopCountdown();
  if (p) {
    try {
      await getHostBridge().cancelAgentTurn(p.sessionId);
    } catch {
      /* 忽略，后端超时兜底 */
    }
    askUserStore.clearPending(p.sessionId, p.ticketId);
  } else {
    askUserStore.closeModal();
  }
  message.info('已取消提问（整轮已取消）');
}

let unsubRequested: (() => void) | null = null;
let unsubResolved: (() => void) | null = null;

onMounted(() => {
  unsubRequested = haloEventBus.on<{
    sessionId?: string;
    ticketId?: string;
    callId?: string;
    questions?: unknown;
  }>('agent:ask-user-requested', (payload) => {
    try {
      const sid = String(payload?.sessionId || '');
      if (!sid) return;
      const saved = askUserStore.putPending({
        sessionId: sid,
        ticketId: String(payload?.ticketId || ''),
        callId: String(payload?.callId || ''),
        questions: payload?.questions,
      });
      if (!saved) return;
      // 后台只红点不弹窗，禁止抢焦点
      if (sid !== (workspaceStore.activeSessionId || '')) return;
      askUserStore.openModal(sid);
      startCountdown();
    } catch (err) {
      console.error('[AskUserModal] ask-user-requested handler failed:', err);
    }
  });
  unsubResolved = haloEventBus.on<{
    sessionId?: string;
    ticketId?: string;
    outcome?: string;
  }>('agent:ask-user-resolved', (payload) => {
    try {
      const sid = String(payload?.sessionId || '');
      if (!sid) return;
      askUserStore.clearPending(sid, String(payload?.ticketId || ''));
      if (payload?.outcome && payload.outcome !== 'submitted') {
        message.info(`问询已结束（${payload.outcome}）`);
      }
    } catch (err) {
      console.error('[AskUserModal] ask-user-resolved handler failed:', err);
    }
  });
});

onUnmounted(() => {
  try {
    unsubRequested?.();
  } catch {
    /* ignore */
  }
  try {
    unsubResolved?.();
  } catch {
    /* ignore */
  }
  unsubRequested = null;
  unsubResolved = null;
});
</script>
