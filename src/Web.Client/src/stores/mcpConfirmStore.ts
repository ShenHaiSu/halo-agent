import { defineStore } from 'pinia';
import { ref, computed } from 'vue';

export interface McpConfirmPending {
  sessionId: string;
  ticketId: string;
  title: string;
  detail: string;
  arrivedAt: number;
}

/** MCP 调用前确认门的前端状态：每个会话至多一个待确认项（与宿主 ConfirmGate 对齐）。 */
export const useMcpConfirmStore = defineStore('mcpConfirm', () => {
  const pendingBySession = ref<Record<string, McpConfirmPending>>({});
  const modalVisible = ref(false);
  const modalSessionId = ref<string | null>(null);
  const submitting = ref(false);

  const pendingCount = computed(() => Object.keys(pendingBySession.value).length);

  function getPending(sessionId: string): McpConfirmPending | null {
    const sid = (sessionId || '').trim();
    if (!sid) return null;
    return pendingBySession.value[sid] || null;
  }

  function hasPending(sessionId: string): boolean {
    return getPending(sessionId) !== null;
  }

  function putPending(p: { sessionId?: string; ticketId?: string; title?: string; detail?: string }): McpConfirmPending | null {
    const sid = String(p.sessionId || '').trim();
    const ticket = String(p.ticketId || '').trim();
    if (!sid || !ticket) return null;
    const pending: McpConfirmPending = {
      sessionId: sid,
      ticketId: ticket,
      title: String(p.title || '确认调用 MCP 工具'),
      detail: String(p.detail || ''),
      arrivedAt: Date.now(),
    };
    pendingBySession.value[sid] = pending;
    openModal(sid);
    return pending;
  }

  function openModal(sessionId: string): boolean {
    const sid = (sessionId || '').trim();
    if (!sid || !pendingBySession.value[sid]) return false;
    modalSessionId.value = sid;
    modalVisible.value = true;
    return true;
  }

  function closeModal(): void {
    modalVisible.value = false;
    modalSessionId.value = null;
  }

  function clearPending(sessionId: string, ticketId?: string): void {
    const sid = (sessionId || '').trim();
    if (!sid) return;
    if (ticketId && pendingBySession.value[sid]?.ticketId !== ticketId) return;
    delete pendingBySession.value[sid];
    if (modalSessionId.value === sid) closeModal();
  }

  return {
    pendingBySession,
    modalVisible,
    modalSessionId,
    submitting,
    pendingCount,
    getPending,
    hasPending,
    putPending,
    openModal,
    closeModal,
    clearPending,
  };
});
