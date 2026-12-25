import type { OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';

const DAY_MS = 86_400_000;

/** 受管工作区目录形态：ws_ + 10 位十六进制。 */
export const ORPHAN_ID_PATTERN = /^ws_[0-9a-f]{10}$/i;

type SnoozeProjection = Record<string, { untilMs: number; days: number }>;

function normalizeId(value: unknown): string {
  return typeof value === 'string' ? value.trim().toLowerCase() : '';
}

function compareOrdinal(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}

function findSnooze(snoozes: SnoozeProjection, key: string): { untilMs: number; days: number } | undefined {
  if (!snoozes || typeof snoozes !== 'object') return undefined;
  const direct = snoozes[key];
  if (direct) return direct;
  for (const [k, v] of Object.entries(snoozes)) {
    if (k.toLowerCase() === key) return v;
  }
  return undefined;
}

/** 目录名与已登记索引的 OrdinalIgnoreCase 差集：形态匹配、未登记、去重升序。 */
export function diffOrphanHistory(sessionIds: string[], registeredIds: string[]): string[] {
  const registered = new Set<string>();
  for (const id of registeredIds ?? []) {
    const key = normalizeId(id);
    if (key) registered.add(key);
  }
  const orphans = new Set<string>();
  for (const id of sessionIds ?? []) {
    const key = normalizeId(id);
    if (!ORPHAN_ID_PATTERN.test(key) || registered.has(key)) continue;
    orphans.add(key);
  }
  return [...orphans].sort(compareOrdinal);
}

/** nowMs < untilMs 才静默；nowMs === untilMs 视为已到期。 */
export function isSnoozed(id: string, nowMs: number, snoozes: SnoozeProjection): boolean {
  const key = normalizeId(id);
  if (!key || !Number.isFinite(nowMs)) return false;
  const entry = findSnooze(snoozes, key);
  return !!entry && Number.isFinite(entry.untilMs) && nowMs < entry.untilMs;
}

/** 仅 1 / 7 / 30 天有效；非法天数返回 nowMs（即不静默）。 */
export function snoozeUntilMs(nowMs: number, days: number): number {
  if (!Number.isFinite(nowMs) || (days !== 1 && days !== 7 && days !== 30)) return nowMs;
  return nowMs + days * DAY_MS;
}

export function remainingSnoozeDays(untilMs: number, nowMs: number): number {
  if (!Number.isFinite(untilMs) || !Number.isFinite(nowMs)) return 0;
  return Math.max(0, Math.ceil((untilMs - nowMs) / DAY_MS));
}

/** 启动角标口径：forceAlert 覆盖静默；静默项仍留在完整清单。 */
export function filterAlertableOrphans(
  items: OrphanWorkspaceHistoryItem[],
  nowMs: number,
  snoozes: SnoozeProjection
): OrphanWorkspaceHistoryItem[] {
  return (items ?? []).filter((item) => item.forceAlert === true || !isSnoozed(item.workspaceId, nowMs, snoozes));
}

function formatByteSize(value: number): string {
  const bytes = Number.isFinite(value) && value > 0 ? value : 0;
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let size = bytes / 1024;
  let idx = 0;
  while (size >= 1024 && idx < units.length - 1) {
    size /= 1024;
    idx++;
  }
  return `${size.toFixed(1)} ${units[idx]}`;
}

/** 删除确认文案：明示 ID、复制入口、路径、占用、来源、精确删除范围与不可恢复警告。 */
export function describeOrphanDeleteConfirm(item: OrphanWorkspaceHistoryItem): string {
  return (
    `工作区 ID：${item.workspaceId}（可在清单行内点击「复制 ID」一键复制）\n` +
    `历史库目录：${item.databasePath}（占用 ${formatByteSize(item.sizeBytes)}）\n` +
    '来源判断：索引中无此工作区，疑似已解绑/残留。\n' +
    '精确删除范围：仅删除该目录下 history.db / 备份 / WAL / SHM 与会话附件，不触碰工作区索引与项目源码文件。\n' +
    '删除后不可恢复，本操作不做备份，请确认是否继续删除。'
  );
}
