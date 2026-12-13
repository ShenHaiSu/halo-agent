import type { TurnSummary } from '@shared/bridge/hostBridge';

export interface FlatTimelineTurn {
  key: string;
  turnId: string;
  turnSeq: number;
  userPreview: string;
  userContent: string;
  finalPreview: string;
  finalBlockId: string | null;
  blocks: number;
  tools: number;
  failed: number;
  durationMs: number;
  chars: number;
  status: string;
  lastRequestId: string;
  anchorKey: string;
  /** 失败归档：上游错误码；老轮为空。 */
  errorCode?: string | null;
  /** 失败归档：可读错误正文；老轮为空。 */
  errorMessage?: string | null;
  /** 失败归档：HTTP 数字状态；路径 B 流内失败为空。 */
  httpStatus?: number | null;
  /** P007：'turn' | 'compact'（缺省 'turn'）。 */
  kind: 'turn' | 'compact' | string;
  /** P007：本次压缩覆盖的消息条数（仅 compact 轮）。 */
  removedMessages: number;
}

export function toFlatTurn(summary: TurnSummary): FlatTimelineTurn {
  const turnId = String(summary.turnId || '');
  return {
    key: turnId,
    turnId,
    turnSeq: Number(summary.turnSeq || 0),
    userPreview: String(summary.userPreview || ''),
    userContent: String(summary.userContent || summary.userPreview || ''),
    finalPreview: String(summary.finalPreview || ''),
    finalBlockId: (summary.finalBlockId as string | null | undefined) ?? null,
    blocks: Number(summary.blocks || 0),
    tools: Number(summary.tools || 0),
    failed: Number(summary.failed || 0),
    durationMs: Number(summary.durationMs || 0),
    chars: Number(summary.chars || 0),
    status: String(summary.status || 'completed'),
    lastRequestId: String(summary.lastRequestId || ''),
    anchorKey: String(summary.anchorKey || turnId),
    errorCode: (summary.errorCode as string | null | undefined) ?? null,
    errorMessage: (summary.errorMessage as string | null | undefined) ?? null,
    httpStatus: typeof summary.httpStatus === 'number' ? (summary.httpStatus as number) : null,
    kind: String(summary.kind || 'turn'), // P007：缺省视为 'turn'
    removedMessages: Number(summary.removedMessages || 0), // P007：缺省 0
  };
}

export function flatBlocks(summaries: TurnSummary[] | null | undefined): FlatTimelineTurn[] {
  const list = Array.isArray(summaries) ? summaries : [];
  return list
    .map(toFlatTurn)
    .filter((t) => t.turnId)
    .sort((a, b) => a.turnSeq - b.turnSeq);
}

export function statusBadge(status: string): string {
  switch (String(status || '').toLowerCase()) {
    case 'truncated':
      return '⏸';
    case 'cancelled':
      return '⏹';
    case 'error':
      return '❌';
    default:
      return '✅';
  }
}

export function processBoxLabel(turn: FlatTimelineTurn): string {
  const parts: string[] = [];
  if (turn.blocks > 0) parts.push(`${turn.blocks} 块`);
  if (turn.tools > 0) parts.push(`${turn.tools} 工具`);
  if (turn.failed > 0) parts.push(`${turn.failed} 失败`);
  const http = typeof turn.httpStatus === 'number' ? turn.httpStatus : null;
  if (http !== null && String(turn.status || '').toLowerCase() === 'error') parts.push(`HTTP ${http}`);
  if (turn.durationMs > 0) parts.push(`${Math.round(turn.durationMs / 1000)}s`);
  return parts.join(' · ') || '过程';
}

/** 失败轮分级入口：401/403 查密钥，404 查模型与协议，429 稍后重试，5xx 重试本轮。 */
export function errorGuideOf(turn: Pick<FlatTimelineTurn, 'errorCode' | 'httpStatus'> | null | undefined): string {
  if (!turn) return '';
  const http = typeof turn.httpStatus === 'number' ? turn.httpStatus : null;
  if (http === 401 || http === 403) return '密钥或权限被拒：去检查密钥（多 Key 管理）后重试本轮';
  if (http === 404) return '模型或协议不存在：查模型名与协议（Chat/Resp）后重试本轮';
  if (http === 429) return '触发限流：稍后重试本轮';
  if (http !== null && http >= 500) return '上游服务异常：重试本轮';
  return '';
}

/** 零块终态轮错误行文案：持久化优先，缺字段回退固定文案。 */
export function terminalErrorText(turn: FlatTimelineTurn | null | undefined): string {
  if (!turn) return '';
  if (String(turn.status || '').toLowerCase() !== 'error') return '';
  const message = String(turn.errorMessage || '').trim();
  const code = String(turn.errorCode || '').trim();
  const http = typeof turn.httpStatus === 'number' ? turn.httpStatus : null;
  if (!message && !code && http === null) return '本轮失败，未生成回复';
  const head = message || '本轮失败，未生成回复';
  const tail = [code ? `（${code}` : '', http !== null ? `${code ? ' · ' : '（'}HTTP ${http}` : '', code || http !== null ? '）' : ''].join(
    ''
  );
  return tail ? `${head}${tail}` : head;
}

export interface SummaryAnchors {
  user: string;
  process: string;
  final: string;
}

/** 零块终态轮判断：首回复前取消/失败时后端只落 user-only 摘要，无过程盒与正文。
 * 命中后展示层隐藏过程盒与“0 个工具”文案，只保留 user 槽与一行紧凑终态。 */
export function isEmptyTerminalTurn(turn: FlatTimelineTurn | null | undefined): boolean {
  if (!turn) return false;
  const status = String(turn.status || '').toLowerCase();
  if (status !== 'cancelled' && status !== 'error') return false;
  if (Number(turn.blocks || 0) !== 0) return false;
  if (Number(turn.tools || 0) !== 0) return false;
  if (Number(turn.failed || 0) !== 0) return false;
  if (String(turn.finalBlockId || '').trim()) return false;
  if (String(turn.finalPreview || '').trim()) return false;
  return true;
}

export function summaryAnchorKeys(turnId: string, finalBlockId?: string | null): SummaryAnchors {
  const base = String(turnId || '');
  const finalKey = String(finalBlockId || '').trim();
  return {
    user: base,
    process: base ? `${base}:process` : ':process',
    final: finalKey || (base ? `${base}:final` : ':final'),
  };
}
