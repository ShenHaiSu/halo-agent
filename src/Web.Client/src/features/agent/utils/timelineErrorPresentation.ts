import type { ComputedRef } from 'vue';
import type { TimelineViewModel } from '@features/agent/composables/timelineViewKey';

/** 摘要区瞬态错误与终态复制文本的共享形状。 */
export type TerminalErrorPayload = {
  code: string;
  message: string;
  httpStatus: number | null;
  requestId: string;
};

/**
 * 摘要区零块行瞬态错误：内存态末轮 lastError 按 requestId 配对，持久化到达后自动让位。
 * requestId 取视图模型的 lastRequestId，与错误态同源，换手瞬间不重排。
 */
export function buildSummaryTransientError(view: ComputedRef<TimelineViewModel>): TerminalErrorPayload | null {
  try {
    const info = view.value.lastErrorInfo;
    if (!info || !info.retry) return null;
    const message = String(info.message || view.value.lastError || '').trim();
    const code = String(info.code || '').trim();
    if (!message && !code) return null;
    const requestId = String(view.value.lastRequestId || '');
    if (!requestId.trim()) return null;
    return {
      code,
      message,
      httpStatus: typeof info.httpStatus === 'number' ? info.httpStatus : null,
      requestId,
    };
  } catch {
    return null;
  }
}

/** 复制终态错误文本：拼 message/code/http/requestId，剪贴板失败不阻断渲染。 */
export async function copyTerminalErrorText(payload: TerminalErrorPayload): Promise<void> {
  try {
    const parts = [
      payload.message || '',
      payload.code ? `code=${payload.code}` : '',
      payload.httpStatus !== null ? `http=${payload.httpStatus}` : '',
      payload.requestId ? `requestId=${payload.requestId}` : '',
    ].filter((s) => !!String(s || '').trim());
    const text = parts.join(' | ');
    if (!text) return;
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) await navigator.clipboard.writeText(text);
  } catch {
    /* 剪贴板失败不阻断渲染 */
  }
}
