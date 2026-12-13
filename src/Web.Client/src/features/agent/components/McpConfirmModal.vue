<template>
  <n-modal
    v-model:show="store.modalVisible"
    preset="card"
    :title="pending?.title || '确认调用 MCP 工具'"
    class="mcp-confirm-modal"
    data-testid="mcp-confirm-modal"
  >
    <div class="mcp-confirm-body">
      <p class="mcp-confirm-detail">{{ pending?.detail }}</p>
      <p class="mcp-confirm-hint">该操作会真正对外部 MCP server 发起调用，请确认是否继续。</p>
    </div>
    <template #footer>
      <div class="mcp-confirm-actions">
        <n-button size="small" :loading="store.submitting" data-testid="mcp-confirm-deny" @click="onResolve(false)"> 拒绝 </n-button>
        <n-button size="small" type="primary" :loading="store.submitting" data-testid="mcp-confirm-approve" @click="onResolve(true)">
          确认执行
        </n-button>
      </div>
    </template>
  </n-modal>
</template>

<script setup lang="ts">
import { computed, onUnmounted } from 'vue';
import { NModal, NButton, useMessage } from 'naive-ui';
import { getHostBridge, haloEventBus } from '@shared/bridge/hostBridge';
import { useMcpConfirmStore } from '@/stores/mcpConfirmStore';

const store = useMcpConfirmStore();
const message = useMessage();

const pending = computed(() => (store.modalSessionId ? store.getPending(store.modalSessionId) : null));

async function onResolve(approved: boolean): Promise<void> {
  const p = pending.value;
  if (!p || store.submitting) return;
  store.submitting = true;
  try {
    const bridge = getHostBridge() as unknown as {
      resolveMcpConfirm?: (
        sessionId: string,
        ticketId: string,
        approved: boolean
      ) => Promise<{ ok: boolean; code?: string; message?: string }>;
    };
    if (typeof bridge.resolveMcpConfirm !== 'function') {
      message.warning('MCP 确认提交通道尚未就绪（resolveMcpConfirm 合入中）');
      return;
    }
    const res = await bridge.resolveMcpConfirm(p.sessionId, p.ticketId, approved);
    if (!res.ok) {
      if (res.code === 'MCP_CONFIRM_TICKET_MISMATCH') {
        message.error('MCP 确认票据已过期（MCP_CONFIRM_TICKET_MISMATCH）');
        store.clearPending(p.sessionId, p.ticketId);
      } else {
        message.warning(res.message || 'MCP 确认提交失败');
      }
      return;
    }
    // 成功：等 agent:mcp-confirm-resolved 事件统一清理；先本地关闭避免重复提交
    store.clearPending(p.sessionId, p.ticketId);
  } catch (e) {
    message.warning(`MCP 确认提交异常：${(e as Error)?.message ?? e}`);
  } finally {
    store.submitting = false;
  }
}

type ConfirmRequestedPayload = { sessionId?: string; ticketId?: string; title?: string; detail?: string };
type ConfirmResolvedPayload = { sessionId?: string; ticketId?: string; outcome?: string };

const offRequested = haloEventBus.on<ConfirmRequestedPayload>('agent:mcp-confirm-requested', (payload) => {
  try {
    store.putPending({
      sessionId: payload?.sessionId,
      ticketId: payload?.ticketId,
      title: payload?.title,
      detail: payload?.detail,
    });
  } catch (err) {
    console.error('[McpConfirmModal] mcp-confirm-requested handler failed:', err);
  }
});

const offResolved = haloEventBus.on<ConfirmResolvedPayload>('agent:mcp-confirm-resolved', (payload) => {
  try {
    if (payload?.sessionId) store.clearPending(payload.sessionId, payload.ticketId);
  } catch (err) {
    console.error('[McpConfirmModal] mcp-confirm-resolved handler failed:', err);
  }
});

onUnmounted(() => {
  offRequested?.();
  offResolved?.();
});
</script>

<style scoped>
.mcp-confirm-body {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.mcp-confirm-detail {
  font-size: 14px;
  color: var(--app-text, #1f2328);
}
.mcp-confirm-hint {
  font-size: 12px;
  color: var(--app-text-3, #8a8f98);
}
.mcp-confirm-actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
</style>
