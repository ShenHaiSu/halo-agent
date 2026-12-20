/** 摘要源菜单目标：复制/重放/分支/删除按轮锚点。 */
export interface HistoryTarget {
  kind: 'user' | 'assistant';
  /** 历史操作消息 ID（真实 message.id），不是 turnId 或 finalBlockId。 */
  id: string;
  text: string;
  /** 破坏性历史操作是否可用；undefined 仅用于兼容旧 live 回退路径。 */
  canReplay?: boolean;
  canBranch?: boolean;
  /** 禁用原因：忙碌、无可用锚点、压缩行或能力缺失。 */
  actionDisabledReason?: string;
  /** 用户分支草稿原文（来自摘要 userContent）。 */
  draftText?: string;
  /** 独立空间分支上下文；编码分支不依赖该对象。 */
  branch?: HistoryBranchContext;
  branchDisabledReason?: string;
}

/** 锚点回合末快照的展示摘要，不参与消息正文渲染。 */
export interface HistoryBranchSnapshot {
  turnNumber: number;
  cardName: string;
  cardLocked: boolean | null;
  worldbookCount: number;
  modelWriteCount: number;
  eventCount: number;
  frozenAtUtc: string;
}

/** 分支谱系仅作展示 provenance，不构成会话从属关系。 */
export interface HistoryBranchProvenance {
  sourceSessionId: string | null;
  sourceSessionTitle?: string | null;
  sourceDeleted: boolean;
  anchorMessageId?: string | null;
  anchorSnapshotId?: string | null;
  anchorTurnId?: string | null;
  anchorTurnNumber?: number | null;
  branchDepth: number;
  /** 宿主返回的当前分支标题与 marker，仅用于展示。 */
  title?: string | null;
  marker?: string | null;
  frozenAtUtc?: string | null;
  snapshotCount?: number | null;
}

export interface HistoryBranchContext {
  sessionId: string;
  anchorMessageId: string;
  anchorText: string;
  turnNumber: number;
  title?: string | null;
  setupComplete?: boolean;
  snapshot?: HistoryBranchSnapshot | null;
  snapshotAvailable?: boolean;
  provenance?: HistoryBranchProvenance | null;
  errorCode?: string | null;
  errorMessage?: string | null;
}

export interface HistoryBranchPreview {
  snapshot?: HistoryBranchSnapshot | null;
  snapshotAvailable?: boolean;
  provenance?: HistoryBranchProvenance | null;
  setupComplete?: boolean;
  errorCode?: string | null;
  errorMessage?: string | null;
}

/** 分支标记可叠加，用于分支的分支展示，不参与会话身份。 */
export function branchMarkerLabel(depth = 1): string {
  const count = Number.isFinite(depth) ? Math.max(1, Math.floor(depth)) : 1;
  return ':branch:'.repeat(count);
}

export function branchDepthInText(value: string): number {
  return String(value || '').split(':branch:').length - 1;
}

/** 后端会在分支标题末尾追加 marker，剥离最后一段以还原来源名称。 */
export function branchSourceTitle(title: string): string {
  const value = String(title || '').trim();
  if (!value || /^branch:branch:[^:]+$/.test(value)) return '';
  return value.replace(/:branch:[^:]+$/, '').trim();
}

export function branchDisplayTitle(title: string, provenance?: HistoryBranchProvenance | null): string {
  const base = String(title || '未命名会话').trim() || '未命名会话';
  const depth = Math.max(0, provenance?.branchDepth || 0, branchDepthInText(base));
  const existing = branchDepthInText(base);
  const missing = Math.max(0, depth - existing);
  if (!depth || !missing) return base;
  return `${base} ${branchMarkerLabel(missing)}`;
}

export function branchProvenanceText(provenance: HistoryBranchProvenance | null | undefined): string {
  if (!provenance) return '';
  if (provenance.sourceDeleted) return '源已删；分支仍可独立继续';
  const name = provenance.sourceSessionTitle || provenance.sourceSessionId;
  return name ? `分支自《${name}》…` : '分支会话';
}

function provenanceRecord(input: unknown): Record<string, unknown> | null {
  if (typeof input === 'string') {
    try {
      input = JSON.parse(input);
    } catch {
      return null;
    }
  }
  return input && typeof input === 'object' && !Array.isArray(input) ? (input as Record<string, unknown>) : null;
}

function provenanceString(record: Record<string, unknown>, ...keys: string[]): string | null {
  for (const key of keys) {
    const value = record[key];
    if (typeof value === 'string' && value.trim()) return value.trim();
  }
  return null;
}

function provenanceNumber(record: Record<string, unknown>, ...keys: string[]): number | null {
  for (const key of keys) {
    if (record[key] === null || record[key] === undefined || record[key] === '') continue;
    const value = Number(record[key]);
    if (Number.isFinite(value) && value >= 0) return value;
  }
  return null;
}

/** 兼容驼峰/下划线 provenance，并在显式空源时保留“源已删”展示态。 */
export function parseHistoryBranchProvenance(
  input: unknown,
  fallback: HistoryBranchProvenance | null = null
): HistoryBranchProvenance | null {
  if (input === null) {
    return fallback ? { ...fallback, sourceSessionId: null, sourceSessionTitle: null, sourceDeleted: true } : null;
  }
  const record = provenanceRecord(input);
  if (!record) return fallback;
  const sourceId = provenanceString(record, 'sourceSessionId', 'source_session_id');
  const snapshotId = provenanceString(record, 'anchorSnapshotId', 'anchor_snapshot_id', 'sourceSnapshotId', 'source_snapshot_id');
  const marker = provenanceString(record, 'marker');
  const title = provenanceString(record, 'title');
  const sourceIdCleared =
    ('sourceSessionId' in record && record.sourceSessionId === null) ||
    ('source_session_id' in record && record.source_session_id === null);
  const deleted = record.sourceDeleted === true || record.source_deleted === true || (sourceIdCleared && !!(marker || title || snapshotId));
  const explicitDepth = provenanceNumber(record, 'branchDepth', 'branch_depth');
  const depth = Math.max(
    1,
    explicitDepth || 0,
    fallback?.branchDepth || 0,
    branchDepthInText(marker || ''),
    branchDepthInText(title || '')
  );
  const provenance: HistoryBranchProvenance = {
    sourceSessionId: deleted ? null : sourceId,
    sourceSessionTitle: deleted
      ? null
      : provenanceString(record, 'sourceSessionTitle', 'source_session_title', 'sourceTitle') || branchSourceTitle(title || '') || null,
    sourceDeleted: deleted,
    anchorMessageId: provenanceString(record, 'anchorMessageId', 'anchor_message_id'),
    anchorSnapshotId: snapshotId,
    anchorTurnId: provenanceString(record, 'anchorTurnId', 'anchor_turn_id', 'sourceTurnId', 'source_turn_id'),
    anchorTurnNumber: provenanceNumber(record, 'anchorTurnNumber', 'anchor_turn_number'),
    branchDepth: depth,
    title,
    marker,
    frozenAtUtc: provenanceString(record, 'frozenAtUtc', 'frozen_at_utc'),
    snapshotCount: provenanceNumber(record, 'snapshotCount', 'snapshot_count'),
  };
  if (!sourceId && !snapshotId && !deleted && !fallback) return null;
  return provenance;
}

/** 剪贴板复制：优先异步接口，失败降级同步方案。 */
export async function copyTextToClipboard(text: string): Promise<boolean> {
  const value = String(text || '');
  if (!value) return false;
  try {
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(value);
      return true;
    }
  } catch {
    /* 降级同步方案 */
  }
  try {
    const ta = document.createElement('textarea');
    ta.value = value;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand('copy');
    document.body.removeChild(ta);
    return ok;
  } catch {
    return false;
  }
}
