import type { SpaceConfigDto } from '@shared/bridge/protocol/hostApi';
import {
  branchDepthInText,
  parseHistoryBranchProvenance,
  type HistoryBranchContext,
  type HistoryBranchPreview,
  type HistoryBranchSnapshot,
} from '@features/session/utils/historyAnchor';

function objectOf(value: unknown): Record<string, unknown> | null {
  if (typeof value === 'string') {
    try {
      value = JSON.parse(value);
    } catch {
      return null;
    }
  }
  return value && typeof value === 'object' && !Array.isArray(value) ? (value as Record<string, unknown>) : null;
}

function textOf(record: Record<string, unknown>, ...keys: string[]): string {
  for (const key of keys) {
    if (typeof record[key] === 'string' && String(record[key]).trim()) return String(record[key]).trim();
  }
  return '';
}

function numberOf(record: Record<string, unknown>, ...keys: string[]): number | null {
  for (const key of keys) {
    const value = Number(record[key]);
    if (record[key] !== null && record[key] !== undefined && Number.isFinite(value) && value >= 0) return value;
  }
  return null;
}

function booleanOf(record: Record<string, unknown>, ...keys: string[]): boolean | null {
  for (const key of keys) {
    if (typeof record[key] === 'boolean') return record[key];
    if (record[key] === 0 || record[key] === 1) return record[key] === 1;
  }
  return null;
}

function arrayOf(value: unknown): unknown[] | null {
  const parsed = objectOf(value);
  if (parsed) return null;
  if (Array.isArray(value)) return value;
  if (typeof value === 'string') {
    try {
      const parsedValue: unknown = JSON.parse(value);
      return Array.isArray(parsedValue) ? parsedValue : null;
    } catch {
      return null;
    }
  }
  return null;
}

function modelWrites(items: unknown[] | null): number {
  if (!items) return 0;
  return items.filter((item) => {
    const record = objectOf(item);
    if (!record) return false;
    return record.source === 'model' || !!record.originCallId || !!record.origin_call_id;
  }).length;
}

/** 只映射宿主明确提供的锚点快照字段，不以当前配置代替锚点终态。 */
export function spaceBranchSnapshotFromUnknown(input: unknown, turnNumber: number, fallbackCardName = ''): HistoryBranchSnapshot | null {
  const record = objectOf(input);
  if (!record) return null;
  const worldbook = arrayOf(record.worldbook) || arrayOf(record.worldbookJson || record.worldbook_json);
  const events = arrayOf(record.events) || arrayOf(record.eventsJson || record.events_json);
  const cardLocked = booleanOf(record, 'cardLocked', 'card_locked');
  const hasSnapshotField = [
    'cardName',
    'cardDisplayName',
    'card_display_name',
    'cardLocked',
    'card_locked',
    'worldbook',
    'worldbookJson',
    'worldbook_json',
    'worldbookCount',
    'worldbook_count',
    'events',
    'eventsJson',
    'events_json',
    'eventCount',
    'event_count',
    'frozenAtUtc',
    'frozen_at_utc',
  ].some((key) => key in record);
  if (!hasSnapshotField) return null;
  return {
    turnNumber: numberOf(record, 'turnNumber', 'turn_number', 'turnSeq', 'turn_seq') ?? turnNumber,
    cardName: textOf(record, 'cardName', 'cardDisplayName', 'card_display_name') || fallbackCardName || '未命名角色卡',
    cardLocked,
    worldbookCount: numberOf(record, 'worldbookCount', 'worldbook_count') ?? worldbook?.length ?? 0,
    modelWriteCount: numberOf(record, 'modelWriteCount', 'model_write_count', 'modelWrites') ?? modelWrites(worldbook),
    eventCount: numberOf(record, 'eventCount', 'event_count') ?? events?.length ?? 0,
    frozenAtUtc: textOf(record, 'frozenAtUtc', 'frozen_at_utc', 'createdUtc', 'created_utc'),
  };
}

/** 配置桥可附带锚点快照时直接 consuming；旧配置仅返回完成态，不伪造快照。 */
export function spaceBranchPreviewFromConfig(config: SpaceConfigDto, context: HistoryBranchContext): HistoryBranchPreview {
  const record = config as unknown as Record<string, unknown>;
  const snapshotKeys = ['branchSnapshot', 'anchorSnapshot', 'turnSnapshot', 'snapshot', 'branchSnapshotJson', 'anchorSnapshotJson'];
  const snapshotKey = snapshotKeys.find((key) => record[key] !== undefined && record[key] !== null);
  const snapshot = snapshotKey
    ? spaceBranchSnapshotFromUnknown(record[snapshotKey], context.turnNumber, config.cardMetadata?.displayName || '')
    : null;
  const provenanceKeys = ['branchSource', 'branchSourceJson', 'branch_source_json', 'provenance'];
  const provenanceKey = provenanceKeys.find((key) => key in record);
  const title = textOf(record, 'title', 'sessionTitle');
  const marker = textOf(record, 'marker', 'branchMarker') || (title.includes(':branch:') ? title : '');
  const hasAnchorField = 'branchAnchorSnapshotId' in record || 'branch_anchor_snapshot_id' in record;
  const rawProvenance = provenanceKey ? record[provenanceKey] : undefined;
  const provenanceCleared = !!provenanceKey && (rawProvenance === null || rawProvenance === 'null') && (hasAnchorField || !!marker);
  const fallback = context.provenance || {
    sourceSessionId: null,
    sourceSessionTitle: null,
    sourceDeleted: false,
    anchorSnapshotId: null,
    branchDepth: Math.max(1, branchDepthInText(marker)),
    title,
    marker,
  };
  const provenance = provenanceKey
    ? provenanceCleared
      ? parseHistoryBranchProvenance(null, fallback)
      : parseHistoryBranchProvenance(rawProvenance, fallback)
    : context.provenance || null;
  const explicitlyMissing = record.snapshotAvailable === false || record.hasSnapshot === false;
  return {
    setupComplete: config.setupComplete,
    snapshot,
    snapshotAvailable: snapshot ? true : explicitlyMissing ? false : undefined,
    provenance,
  };
}
