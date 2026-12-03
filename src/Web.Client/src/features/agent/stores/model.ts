/** need21-F03：agent 域共享瞬态模型（非 store：类型 + 单例 state + 纯函数 + 运行时上下文 DI）。
 * 4 小 store 与旧转发共用同一份 state，响应式语义与旧 agentStore.ts 一致；跨 store 读经此处参数/事件，不直 import 其他 store。
 */
import { ref } from 'vue';
import type { ChatImageRef } from '@shared/bridge/hostBridge';
import { haloEventBus } from '@shared/bridge/hostBridge';

/** 本地乐观用户形态（与会话域同形，避免跨层引用触边界门）。 */
export type AgentPendingStatus = 'sending' | 'confirmed' | 'failed' | 'cancelled' | 'superseded';
export interface PendingUser {
  key: string;
  requestId: string;
  sessionId: string;
  content: string;
  images: ChatImageRef[];
  previews: Record<string, string>;
  createdAtUtc: string;
  status: AgentPendingStatus;
  errorCode?: string | null;
  confirmedId?: string | null;
}

export type StreamSegKind = 'text' | 'reasoning' | 'tool';
export interface StreamSeg {
  key: string;
  kind: StreamSegKind;
  iteration: number;
  blockId?: string | null;
  seq?: number | null;
  tag?: string | null;
  /** need02-P2：续写键 requestId（保留 iteration 做明细分节；05 R4 新 requestId 不复用）。 */
  runId?: string;
  text?: string;
  callId?: string;
  persisted?: boolean;
}
/** 迟到 tag 事件：delta 仍在 rAF 缓冲时先记 override，seg 建成再消费。只存标签不存正文。 */
export interface PendingTagOverride {
  tag: 'process' | 'final';
  reason: 'demote' | 'finalize' | 'flip';
}

export type AgentToolCardStatus = 'running' | 'done' | 'error';

export interface AgentToolCard {
  callId: string;
  blockId?: string | null;
  seq?: number | null;
  functionName: string;
  argsJson: string;
  status: AgentToolCardStatus;
  resultText: string;
  exitCode: number | null;
  durationMs: number | null;
  iteration: number;
  /** need12 R1：流式参数已接收字节（UTF-8，后端节流发布；旧后端回退估算）。 */
  receivedBytes: number;
  /** need12 R1：工具落盘字节（WriteFileTool 完成态回填）。 */
  fileBytes?: number | null;
  images?: ChatImageRef[];
  /** 该工具消息在统一仓储中的标识（空=尚未落盘）。 */
  messageId?: string;
  /** need23-R1：结果是否已落盘（ToolMessagePersisted 到达后为 true）。 */
  persisted?: boolean;
  /** S6 §4.4：机器可判错误码（view_image 四态 IMAGE_TOO_LARGE/NOT_AN_IMAGE/IMAGE_MISSING/PATH_TRAVERSAL 等）；
   *  空/缺省 = 成功或老后端未透传，渲染层按 status 兜底。 */
  errorCode?: string | null;
}

/** sendPrompt 可选第二参：base64 附件（老形状兼容，kind 可省略）。 */
export interface AgentSendAttachment {
  kind?: 'base64';
  attId: string;
  fileName: string;
  mime: string;
  base64: string;
}

/** 复用会话内已存储图片：只传 imageId，不接受 relPath。 */
export interface AgentSendStoredMedia {
  kind: 'stored';
  imageId: string;
  fileName: string;
  mime: string;
}

export type AgentSendMedia = AgentSendAttachment | AgentSendStoredMedia;

/** 截断已提交但尚未成功发送的恢复项，仅存活于当前应用生命周期。 */
export interface PendingReplay {
  workspaceId: string;
  sessionId: string;
  anchorMessageId: string;
  text: string;
  media: AgentSendMedia[];
  recoveryToken?: string;
  createdAt: number;
}

export interface AgentTelemetry {
  protocol: string;
  ttftMs: number | null;
  totalMs: number | null;
  inputTokens: number;
  outputTokens: number;
  cachedTokens: number;
  // need05-01：Σ账单 + 占用态 + 流式估算（与 znaide round_est + ≈ 同语义）
  billedPrompt: number;
  billedCompletion: number;
  occupancyState: string;
  liveEst: number;
  /** Main-pump counters (poll/batch/gap/resync); absent until the first pump report. */
  pumpPolls?: number;
  pumpBatches?: number;
  pumpGaps?: number;
  pumpResyncs?: number;
}

/** 单会话瞬态（TurnStore 统一模型：持久态归 workspaceStore，瞬态归这里） */
export interface AgentTurnState {
  sessionId: string;
  streamingText: string;
  streamingReasoning: string;
  streamingActive: boolean;
  isGenerating: boolean;
  /** 显式压缩忙态；不得由提示文案嗅探。 */
  compacting: boolean;
  toolCards: AgentToolCard[];
  /** 已落盘轮次剪掉的工具卡终态快照：供流态装配继续渲染本轮历史；只追加、轮末随容器清空、有界。 */
  graduatedCards: AgentToolCard[];
  telemetry: AgentTelemetry;
  turnNotice: string;
  lastError: string;
  /** need22-P2 F5：结构化错误（code/message/retry），lastError 字符串保留兼容模板 */
  lastErrorInfo: { code: string; message: string; retry: boolean; httpStatus?: number | null } | null;
  /** need22-P2 F2：本轮 requestId（uuid，去重键；空=无进行中轮） */
  requestId: string;
  /** need22-P2 F5：失败重试用原文（成功/新发后清空） */
  lastPrompt: string;
  /** 失败重试用附件（含图重发带图；成功/新发后更新） */
  lastAttachments: AgentSendAttachment[];
  /** 本轮完整媒体（base64 + stored），失败重试继续携带。 */
  lastMedia: AgentSendMedia[];
  /** 截断已提交但尚未发送的恢复项（仅内存态，重启不恢复）。 */
  pendingReplay: PendingReplay | null;
  /** need02-P1：乐观 user（分桶天然隔离；null=无 pending；仅视图层 overlay，不写 jsonl） */
  pendingUser: PendingUser | null;
  /** need02-P3：轮末交接窗（reloadNow 已就位、流容器尚未清空的 300ms；内嵌 LiveBody 与终态交叉淡入淡出用）。 */
  liveCompleting: boolean;
  /** 轮末对账（重新拉取落盘消息）已完成，稳态块可以上屏。 */
  steadyReady: boolean;
  /** 交接窗内冻结的本轮 requestId：requestId 会在收尾清空，摘要对账仍须按轮精确匹配。 */
  handoffRequestId: string;
  /** 迟到 BlockTagUpdated 的轻量覆盖表（key=blockId）；建 seg 时消费，清桶时丢弃。 */
  pendingTagOverrides: Record<string, PendingTagOverride>;
  updatedAt: number;
  /** need13：主会话子进度（瞬态，不持久化） */
  subAgents: { total: number; done: number; waiting: boolean; items: Array<{ subId: string; label: string; status: string }> };
  curIteration: number;
  segs: StreamSeg[];
  toolCardIndex: Record<string, number>;
}

export interface TurnEventPayload {
  sessionId: string;
  kind: string;
  payload?: Record<string, unknown> | null;
  timestamp?: number;
}

// ---- 单例 state（旧 store 内 ref 上移，4 store 共享同一份） ----
/** 按 sessionId 分桶的瞬态（唯一真相；后台会话事件按 evt.sessionId 落桶）。 */
export const turns = ref<Record<string, AgentTurnState>>({});
/** need04-03/04：本轮去重与归并快照 */
export const dirtyPersisted = ref<Record<string, boolean>>({});
export const lastTurnSnapshot = ref<
  Record<string, { toolCards: AgentToolCard[]; reasoning: string; text: string; at: number; tags?: Record<string, string> }>
>({});
/** need22-P2 F2：已见 requestId（后端回显去重；有界防涨） */
export const seenRequestIds = ref<Record<string, number>>({});
/** 当前会话（旧转发自 sessionStore 同步 + session:switched 事件；store 内只读此 ref）。 */
export const activeSessionId = ref<string>('');
/** 当前工作区（旧转发自 workspaceStore 同步；仅 activeKey 用）。 */
export const activeWorkspaceId = ref<string>('');
/** 回退协议（旧转发自 configStore 同步；resetTurnState 用）。 */
export const fallbackProtocol = ref<string>('chat');

export const turnStartMarks: Record<string, number> = {};

export function emptyTelemetry(protocol = 'chat'): AgentTelemetry {
  return {
    protocol,
    ttftMs: null,
    totalMs: null,
    inputTokens: 0,
    outputTokens: 0,
    cachedTokens: 0,
    billedPrompt: 0,
    billedCompletion: 0,
    occupancyState: 'known',
    liveEst: 0,
  };
}

export function emptyTurnState(sessionId: string, protocol = 'chat'): AgentTurnState {
  return {
    sessionId,
    streamingText: '',
    streamingReasoning: '',
    streamingActive: false,
    isGenerating: false,
    compacting: false,
    toolCards: [],
    graduatedCards: [],
    telemetry: emptyTelemetry(protocol),
    turnNotice: '',
    lastError: '',
    lastErrorInfo: null,
    requestId: '',
    lastPrompt: '',
    lastAttachments: [],
    lastMedia: [],
    pendingReplay: null,
    pendingUser: null,
    liveCompleting: false,
    steadyReady: false,
    handoffRequestId: '',
    pendingTagOverrides: {},
    updatedAt: Date.now(),
    subAgents: { total: 0, done: 0, waiting: false, items: [] },
    curIteration: 0,
    segs: [],
    toolCardIndex: {},
  };
}

export function ensureTurn(sessionId: string): AgentTurnState {
  const sid = (sessionId || '').trim();
  if (!sid) return emptyTurnState('');
  let t = turns.value[sid];
  if (!t) {
    t = emptyTurnState(sid, fallbackProtocol.value);
    turns.value[sid] = t;
  }
  return t;
}

export function getTurn(sessionId: string): AgentTurnState | null {
  const sid = (sessionId || '').trim();
  if (!sid) return null;
  return turns.value[sid] || null;
}

/** need02-P1：pending 读写（分桶隔离；调用方不得就地改 PendingUser 字段外对象）。 */
export function getPendingUser(sessionId: string): PendingUser | null {
  const t = getTurn(sessionId);
  return t?.pendingUser || null;
}
export function setPendingUser(sessionId: string, pending: PendingUser | null): void {
  const t = ensureTurn(sessionId);
  t.pendingUser = pending;
  touch(t);
}
export function dropPendingUser(sessionId: string): void {
  const t = getTurn(sessionId);
  if (t && t.pendingUser) {
    t.pendingUser = null;
    touch(t);
  }
}

export function touch(t: AgentTurnState): void {
  t.updatedAt = Date.now();
}

export function rebuildIndex(t: AgentTurnState): void {
  const m: Record<string, number> = {};
  for (let i = 0; i < t.toolCards.length; i++) {
    const c = t.toolCards[i];
    if (c && c.callId) m[c.callId] = i;
  }
  t.toolCardIndex = m;
}

export function cardById(t: AgentTurnState, callId: string): AgentToolCard | null {
  const i = t.toolCardIndex[callId];
  if (i === undefined) return t.toolCards.find((c) => c.callId === callId) || null;
  return t.toolCards[i] || null;
}

export function truncateText(s: string, max = 6000): string {
  if (!s) return '';
  return s.length > max ? s.slice(0, max) + '\n...（输出过长已截断）' : s;
}

export function toast(kind: 'info' | 'success' | 'warning' | 'error', text: string): void {
  try {
    (window as unknown as { $message?: Record<string, (s: string) => void> }).$message?.[kind]?.(text);
  } catch {
    /* 无消息通道时静默 */
  }
}

/** need22-P2 F2：uuid（crypto 优先，降级 Math.random）。 */
export function newRequestId(): string {
  try {
    const c = (globalThis as unknown as { crypto?: { randomUUID?: () => string } }).crypto;
    if (c && typeof c.randomUUID === 'function') return c.randomUUID().replace(/-/g, '');
  } catch {
    /* fall through */
  }
  return `req_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 12)}`;
}

export function markSeenRequest(reqId: string): void {
  const id = (reqId || '').trim();
  if (!id) return;
  seenRequestIds.value[id] = Date.now();
  const keys = Object.keys(seenRequestIds.value);
  if (keys.length > 500) {
    for (const k of keys.slice(0, keys.length - 500)) delete seenRequestIds.value[k];
  }
}

function segKeyOf(sid: string, kind: string, iteration: number, n: number): string {
  return sid.slice(-6) + '-' + String(iteration) + '-' + kind + '-' + String(n);
}
export function tailSeg(t: AgentTurnState): StreamSeg | null {
  return t.segs.length ? t.segs[t.segs.length - 1] : null;
}
export function pushTextSeg(
  t: AgentTurnState,
  kind: 'text' | 'reasoning',
  chunk: string,
  blockId?: string | null,
  seq?: number | null,
  tag?: string | null
): void {
  // need02-P2：续写键放宽到 runId（= requestId，兼容旧 iteration 分节；05 R4 新轮新 requestId）。
  const runId = String(t.requestId || '');
  const tail = tailSeg(t);
  const tailBid = String(tail?.blockId || '');
  const curBid = String(blockId || '');
  const sameBlock = !tailBid || !curBid || tailBid === curBid;
  if (
    tail &&
    tail.kind === kind &&
    tail.iteration === t.curIteration &&
    !tail.persisted &&
    String(tail.runId || '') === runId &&
    sameBlock
  ) {
    tail.text = (tail.text || '') + chunk;
    if (blockId && !tail.blockId) tail.blockId = blockId;
    if (typeof seq === 'number' && seq > 0 && !(tail.seq && tail.seq > 0)) tail.seq = seq;
    if (tag && !tail.tag) tail.tag = tag;
    consumePendingTag(t, tail);
    return;
  }
  const n = t.segs.length;
  const seg: StreamSeg = {
    key: segKeyOf(t.sessionId, kind, t.curIteration, n),
    kind,
    iteration: t.curIteration,
    runId,
    text: chunk,
    blockId: blockId ?? null,
    seq: seq ?? null,
    tag: tag ?? null,
  };
  t.segs.push(seg);
  consumePendingTag(t, seg);
}

/** 唯一 final：新 final 出现时旧 final 必须让位，与后端 FlipStaleFinal 语义对齐。 */
export function markSoleFinal(t: AgentTurnState, seg: StreamSeg): void {
  for (const s of t.segs) {
    if (s.tag === 'final' && s !== seg) s.tag = 'process';
  }
  seg.tag = 'final';
}

/** seg 建成或补齐 blockId 后消费迟到 tag；命中 final 时顺带维持唯一性。 */
function consumePendingTag(t: AgentTurnState, seg: StreamSeg): void {
  const bid = String(seg.blockId || '');
  const override = bid ? t.pendingTagOverrides[bid] : undefined;
  if (!override) return;
  if (override.tag === 'final') markSoleFinal(t, seg);
  else seg.tag = override.tag;
  delete t.pendingTagOverrides[bid];
}

export function demotePending(t: AgentTurnState): void {
  for (const s of t.segs) {
    if (s.tag === 'pending') s.tag = 'process';
  }
}

export function finalizePending(t: AgentTurnState): string | null {
  // 先清旧 final，再从后往前选最后一个非空 text：轮末任何时刻全轮至多一个 final。
  for (const s of t.segs) {
    if (s.tag === 'final') s.tag = 'process';
  }
  let finalId: string | null = null;
  for (let i = t.segs.length - 1; i >= 0; i--) {
    const s = t.segs[i];
    if (s.kind !== 'text') continue;
    if (!s.text || !s.text.trim()) continue;
    markSoleFinal(t, s);
    finalId = s.blockId || s.key;
    break;
  }
  for (const s of t.segs) {
    if (s.tag === 'pending') s.tag = 'process';
  }
  return finalId;
}
export function pushToolSeg(t: AgentTurnState, callId: string, blockId?: string | null, seq?: number | null): void {
  if (!callId) return;
  const runId = String(t.requestId || '');
  const tail = tailSeg(t);
  if (tail && tail.kind === 'tool' && tail.callId === callId && tail.iteration === t.curIteration && String(tail.runId || '') === runId) {
    if (blockId && !tail.blockId) tail.blockId = blockId;
    if (typeof seq === 'number' && seq > 0 && !(tail.seq && tail.seq > 0)) tail.seq = seq;
    if (!tail.tag) tail.tag = 'process';
    return;
  }
  t.segs.push({
    key: segKeyOf(t.sessionId, 'tool', t.curIteration, t.segs.length),
    kind: 'tool',
    iteration: t.curIteration,
    runId,
    callId,
    blockId: blockId ?? null,
    seq: seq ?? null,
    tag: 'process',
  });
}
/**
 * need23-R7：按 iteration 标记「正文/思考」段已落盘（工具段不动）。
 * 背景：assistant 消息落盘时只含 content/reasoning + tool_calls 声明，**不含 tool 回包**；
 * 工具回包要等执行完才落盘（ToolMessagePersisted）。若此刻把工具段也标 persisted，
 * 工具会同时从活动容器与稳态消失（成因 B 的时序洞）。
 */
export function markIterationTextPersisted(t: AgentTurnState, iteration: number): void {
  if (!iteration) return;
  for (const s of t.segs) {
    if (s.iteration === iteration && s.kind !== 'tool') s.persisted = true;
  }
}

/** need23-R7：按 callId 标记单条工具段已落盘（工具回包落盘时逐条毕业）。 */
export function markToolSegPersisted(t: AgentTurnState, callId: string): void {
  if (!callId) return;
  for (const s of t.segs) {
    if (s.kind === 'tool' && s.callId === callId) s.persisted = true;
  }
}

/** 保留旧入口（全量标记）：仅供轮末收尾等确知"该轮全部落盘"的场景使用。 */
export function markIterationPersisted(t: AgentTurnState, iteration: number): void {
  if (!iteration) return;
  for (const s of t.segs) {
    if (s.iteration === iteration) s.persisted = true;
  }
}

/** 事件目标会话：evt.sessionId 为空回退当前会话（旧 resolveTargetSession 语义；三 store 事件路由共用）。 */
export function resolveTargetSession(evtSessionId: string | undefined | null): string {
  const s = (evtSessionId || '').trim();
  if (s) return s;
  return activeSessionId.value;
}

// ---- 旧转发同步入口（供 stores/agentStore.ts；新 store 不直读其他 store） ----
export function setActiveSessionId(sid: string): void {
  activeSessionId.value = (sid || '').trim();
}
export function setActiveWorkspaceId(wid: string): void {
  activeWorkspaceId.value = (wid || '').trim();
}
export function setFallbackProtocol(p: string): void {
  if (p) fallbackProtocol.value = p;
}
let sessionSyncBound = false;
/** 各小 store bind 时调用：订阅 session:switched（F04 起由 session 域 emit；当前由旧转发桥接 emit）。 */
export function ensureSessionSync(): void {
  if (sessionSyncBound) return;
  sessionSyncBound = true;
  haloEventBus.on<{ sessionId?: string; workspaceId?: string }>('session:switched', (p) => {
    try {
      if (p && typeof p.sessionId === 'string') setActiveSessionId(p.sessionId);
      if (p && typeof p.workspaceId === 'string') setActiveWorkspaceId(p.workspaceId);
    } catch {
      /* 同步永不阻断 */
    }
  });
}
