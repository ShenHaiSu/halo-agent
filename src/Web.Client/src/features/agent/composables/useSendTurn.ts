import { computed, onMounted, onUnmounted } from 'vue';
import { useDialog, useMessage } from 'naive-ui';
import { haloEventBus } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSubSessionStore } from '@/stores/subSessionStore';
import { useAgentTurn } from '@features/agent/stores/useAgentTurn';
import { useAgentStream } from '@features/agent/stores/useAgentStream';
import { useAgentCards } from '@features/agent/stores/useAgentCards';
import { useAgentTelemetry } from '@features/agent/stores/useAgentTelemetry';
import { toSendPayload, validateAttachments, DROP_REASON_TEXT } from '@shared/utils/composerModel';
import { useSpaceStore } from '@/stores/spaceStore';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import { missingConfigSections, type ConfigSectionKey } from '@features/roleplay/model/spaceConfig';
import type { ComposerApi } from './useComposer';

export function useSendTurn(c: ComposerApi) {
  const message = useMessage();
  const dialog = useDialog();
  const workspaceStore = useWorkspaceStore();
  const spaceStore = useSpaceStore();
  const configStore = useSpaceConfigStore();
  const turn = useAgentTurn();
  const stream = useAgentStream();
  const cards = useAgentCards();
  const telemetry = useAgentTelemetry();
  const isRoleplay = computed(() => spaceStore.activeSpaceKind === 'roleplay');
  const canSend = computed(() => {
    if (isRoleplay.value) {
      const cfg = configStore.config;
      return (
        !!spaceStore.activeSessionId &&
        !!cfg?.setupComplete &&
        !!cfg.cardParseable &&
        !(workspaceStore as unknown as { isHistoryReadonly?: boolean }).isHistoryReadonly
      );
    }
    return (
      !!(workspaceStore.activeSessionId || workspaceStore.activeSession?.id) &&
      !(workspaceStore as unknown as { isHistoryReadonly?: boolean }).isHistoryReadonly
    );
  });
  const subWaiting = computed(() => cards.subAgents?.waiting === true);
  const subDone = computed(() => cards.subAgents?.done ?? 0);
  const subTotal = computed(() => cards.subAgents?.total ?? 0);
  /** 打开最新创建的子会话（列表按创建时间倒序，首项即最新创建）。 */
  async function openLatestSub(): Promise<void> {
    try {
      const s = useSubSessionStore();
      const wsId = workspaceStore.activeWorkspaceId || '';
      const parent = workspaceStore.activeSessionId || '';
      if (!wsId || !parent) return;
      await s.refreshList(wsId, parent);
      const latest = s.subs[0];
      if (latest) await s.enterSub(wsId, parent, latest.id);
    } catch {
      /* ignore */
    }
  }
  async function handleCompactCommand(): Promise<void> {
    const sid = workspaceStore.activeSessionId || workspaceStore.activeSession?.id || '';
    c.clearDraft();
    if (!sid) return;
    workspaceStore.touchSessionTime(sid);
    await workspaceStore.compactSession(sid);
  }
  async function handleSend(): Promise<void> {
    if (stream.isGenerating || c.askMasked.value) return;
    if ((workspaceStore as unknown as { isHistoryReadonly?: boolean }).isHistoryReadonly) {
      message.warning('历史版本只读，不可继续对话，可分支');
      return;
    }
    if (isRoleplay.value && !canSend.value) {
      const cfg = configStore.config;
      const missing: ConfigSectionKey[] = cfg ? missingConfigSections(cfg) : ['card', 'worldbook', 'event'];
      haloEventBus.emitLocal('roleplay:config-incomplete', { missing });
      message.warning(missing.length > 0 ? `缺少必要配置：${missing.join('、')}` : '配置未就绪，无法发送');
      return;
    }
    if (!canSend.value) return;
    c.readEditorToDraft();
    // need22-F02/F03：仅含 skill 段（无任何文字）也算非空，可发送；
    // text 里带 [[skill:<scope>/<name>]] marker，原样发给后端（后端在发包前展开正文）。
    if (c.isEmptyDraft()) return;
    const payload = await toSendPayload(c.getDraft());
    const textOnly = payload.text.replace(/\[image:[^\]]+\]/g, '').trim();
    if (textOnly === '/compact') {
      await handleCompactCommand();
      return;
    }
    let attachments = payload.attachments;
    let text = payload.text;
    const hasInvalid = c.attachmentList.value.some((a) => a.status !== 'ready');
    // S7-E1：入口三段式预算（个数 → 单体 → 总量），超限逐项提示；占位符同步清理，不留悬空 [image:attId]。
    // 之后仍按模型 maxImages 截最新 N 张（产品级护栏，保最新丢最旧，与后端张数盘同向）。
    const validated = validateAttachments(text, attachments);
    attachments = validated.kept;
    text = validated.text;
    const overMax = attachments.length > c.maxImages.value;
    if (overMax) {
      const kept = attachments.slice(attachments.length - c.maxImages.value);
      const keptIds = new Set(kept.map((a) => a.attId));
      const cut = attachments.filter((x) => !keptIds.has(x.attId));
      for (const a of cut) text = text.split(`[image:${a.attId}]`).join('');
      attachments = kept;
    }
    if (validated.dropped.length > 0) {
      const detail = validated.dropped
        .slice(0, 3)
        .map((d) => `${d.fileName}（${DROP_REASON_TEXT[d.reason]}）`)
        .join('、');
      const more = validated.dropped.length > 3 ? ` 等共 ${validated.dropped.length} 张` : '';
      message.warning(`已跳过 ${validated.dropped.length} 张图片：${detail}${more}`);
    } else if (overMax) {
      message.warning(`图片超限，仅发送最新 ${c.maxImages.value} 张`);
    }
    if (!text.trim() && attachments.length === 0) {
      if (hasInvalid) message.warning('图片不可用（超限或需重新添加），且无文字可发送');
      return;
    }
    if (hasInvalid && attachments.length === 0 && text.trim()) message.warning('不可用的图片已跳过，仅发送文字');
    if (attachments.length > 0 && !c.supportsVision.value) {
      try {
        const skipKey = 'halo-skip-novision-warn';
        const alreadySkipped = window.localStorage.getItem(skipKey) === '1';
        if (!alreadySkipped) {
          const confirmed = await new Promise<'strip' | 'cancel' | null>((resolve) => {
            dialog.warning({
              title: '当前模型不支持看图',
              content: '发送时将自动忽略图片（文字仍发送），是否继续？',
              positiveText: '剥离图片后发送',
              negativeText: '取消',
              onPositiveClick: () => {
                try {
                  window.localStorage.setItem(skipKey, '1');
                } catch {
                  /* ignore */
                }
                resolve('strip');
                return true;
              },
              onNegativeClick: () => {
                resolve('cancel');
                return true;
              },
              onClose: () => {
                resolve(null);
                return true;
              },
            });
          });
          if (confirmed === 'cancel' || confirmed === null) return;
          // confirmed === 'strip'：剥离图片后发送（并记住「不再提示」，下次直接剥离发送）
        }
        // 「不再提示」已开启，或用户选「剥离图片后发送」：去图并仅发文字
        for (const a of attachments) {
          text = text.split(`[image:${a.attId}]`).join('');
        }
        attachments = [];
      } catch {
        /* 确认框异常则保留原图继续发送（由后端剥离/拒绝） */
      }
    }
    if (await turn.sendPrompt(text, attachments)) {
      c.clearDraft();
      // 首条消息发送成功后宿主原子锁卡；立即回读配置，让锁定态/就绪态及时反映到前端。
      if (isRoleplay.value) void configStore.loadForSession(spaceStore.activeSessionId);
    }
  }
  function handleStop(): void {
    void turn.stopGenerating();
  }
  function handleGlobalKeydown(e: KeyboardEvent): void {
    if (e.key === 'Escape' && stream.isGenerating) handleStop();
  }
  function focusInput(): void {
    c.focusInput();
  }
  let unsubs: Array<() => void> = [];
  onMounted(() => {
    turn.bindTurn();
    stream.bindStream();
    cards.bindCards();
    telemetry.bindTelemetry();
    window.addEventListener('keydown', handleGlobalKeydown);
    c.restoreForSession();
    unsubs.push(
      haloEventBus.on<{ text?: string; sessionId?: string }>('chat:prefill-draft', (payload) => {
        try {
          const sid = String(payload?.sessionId || '');
          if (sid && sid !== (workspaceStore.activeSessionId || '')) return;
          c.insertTextAtCaret(String(payload?.text || ''));
          focusInput();
        } catch {
          /* ignore */
        }
      })
    );
    unsubs.push(
      haloEventBus.on<{ sessionId?: string }>('agent:ask-user-requested', (payload) => {
        try {
          const sid = String(payload?.sessionId || '');
          if (sid && sid !== (workspaceStore.activeSessionId || '')) return;
          c.setAskMasked(true);
        } catch {
          /* ignore */
        }
      })
    );
    const unmask = (payload: { sessionId?: string }) => {
      try {
        const sid = String(payload?.sessionId || '');
        if (sid && sid !== (workspaceStore.activeSessionId || '')) return;
        c.setAskMasked(false);
      } catch {
        /* ignore */
      }
    };
    unsubs.push(haloEventBus.on<{ sessionId?: string }>('agent:ask-user-resolved', unmask));
    unsubs.push(haloEventBus.on<{ sessionId?: string }>('agent:ask-user-dismissed', unmask));
    unsubs.push(
      haloEventBus.on<{ sessionId?: string }>('agent:turn-event', (payload) => {
        try {
          const p = payload as unknown as { sessionId?: string; kind?: string };
          if (p && (p.kind === 'TurnCompleted' || p.kind === 'TurnCancelled' || p.kind === 'TurnError')) unmask(p);
        } catch {
          /* ignore */
        }
      })
    );
  });
  onUnmounted(() => {
    window.removeEventListener('keydown', handleGlobalKeydown);
    for (const u of unsubs) {
      try {
        u();
      } catch {
        /* ignore */
      }
    }
    unsubs = [];
  });
  return { canSend, subWaiting, subDone, subTotal, openLatestSub, handleSend, handleStop };
}
export type SendTurn = ReturnType<typeof useSendTurn>;
