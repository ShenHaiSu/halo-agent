/**
 * 子会话状态与列表纯逻辑：状态归一化/元信息、创建时间倒序比较、搜索过滤。
 * 排序口径的单源在后端子会话列表接口，本模块只复刻同口径做过滤后保序与显示兜底，不得当第二真相源。
 */
import { isBadTime } from '@shared/utils/timeFormat';
import type { SessionMetadata } from '@shared/bridge/hostBridge';

export type SubSessionStatusTagType = 'info' | 'warning' | 'success' | 'error' | 'default';

export interface SubSessionStatusMeta {
  /** 归一化后的状态原文（小写、去空白；未知值保留原文形态由上层兜底判定）。 */
  status: string;
  /** 行内短标签（面板行与子会话头部徽标共用）。 */
  label: string;
  /** 顶栏胶囊文案（带「子会话」前缀，与既有胶囊口径一致）。 */
  capsuleLabel: string;
  tagType: SubSessionStatusTagType;
  /** 行内状态点配色类名（既有语义色系，不硬编码新色板）。 */
  dotClass: string;
}

const META_BY_STATUS: Record<string, { label: string; capsuleLabel: string; tagType: SubSessionStatusTagType; dotClass: string }> = {
  running: {
    label: '运行中',
    capsuleLabel: '子会话运行中',
    tagType: 'info',
    dotClass: 'bg-blue-500',
  },
  pending: {
    label: '排队中',
    capsuleLabel: '子会话排队中',
    tagType: 'warning',
    dotClass: 'bg-amber-500',
  },
  succeeded: {
    label: '已完成',
    capsuleLabel: '子会话已完成',
    tagType: 'success',
    dotClass: 'bg-emerald-500',
  },
  failed: {
    label: '失败',
    capsuleLabel: '子会话失败',
    tagType: 'error',
    dotClass: 'bg-rose-500',
  },
  cancelled: {
    label: '已取消',
    capsuleLabel: '子会话已取消',
    tagType: 'default',
    dotClass: 'bg-zinc-400',
  },
  truncated: {
    label: '截断停止',
    capsuleLabel: '子会话截断停止',
    tagType: 'warning',
    dotClass: 'bg-amber-500',
  },
};

const UNKNOWN_META = {
  label: '子会话',
  capsuleLabel: '子会话',
  tagType: 'default' as SubSessionStatusTagType,
  dotClass: 'bg-zinc-400',
};

/** 状态字符串归一化：小写、去首尾空白；非字符串一律收敛为空串。 */
export function normalizeSubSessionStatus(raw: unknown): string {
  return typeof raw === 'string' ? raw.trim().toLowerCase() : '';
}

/** 状态元信息：七态全覆盖，未知/空值走兜底文案与 default 类型。 */
export function getSubSessionStatusMeta(raw: unknown): SubSessionStatusMeta {
  const status = normalizeSubSessionStatus(raw);
  const meta = META_BY_STATUS[status] ?? UNKNOWN_META;
  return { status, ...meta };
}

/** 短 id：完整 id 后 6 位，仅供展示与搜索命中，绝不流向跳转。 */
export function getSubSessionShortId(id: string): string {
  return String(id ?? '').slice(-6);
}

/**
 * 创建时间倒序比较器（复刻后端口径）：
 * 正常时间在前按创建时间倒序；坏时间（空/零值年/非法/年<2000，经既有坏时间判定）垫底；
 * 同刻或同为坏时间时按完整 id 降序保稳定。返回负数表示 a 应排在 b 前。
 */
export function compareSubSessionsNewestFirst(
  a: Pick<SessionMetadata, 'id' | 'createdAtUtc'>,
  b: Pick<SessionMetadata, 'id' | 'createdAtUtc'>
): number {
  const aBad = isBadTime(a.createdAtUtc);
  const bBad = isBadTime(b.createdAtUtc);
  if (aBad !== bBad) return aBad ? 1 : -1;
  if (!aBad) {
    const diff = new Date(b.createdAtUtc).getTime() - new Date(a.createdAtUtc).getTime();
    if (diff !== 0) return diff;
  }
  const aId = String(a.id ?? '');
  const bId = String(b.id ?? '');
  if (aId === bId) return 0;
  return aId < bId ? 1 : -1;
}

/** 按创建时间倒序返回新数组（不改入参组），供过滤后保序与显示兜底。 */
export function sortSubSessionsNewestFirst<T extends Pick<SessionMetadata, 'id' | 'createdAtUtc'>>(subs: readonly T[]): T[] {
  return [...subs].sort(compareSubSessionsNewestFirst);
}

/**
 * 搜索过滤：按标签/标题/任务/完整 id/短 id/状态中文标签与状态原文做子串命中（大小写不敏感）。
 * 只删项、不改相对序、不原地改入参；空关键词原样返回。
 */
export function filterSubSessions<T extends SessionMetadata>(subs: readonly T[], keyword: string): T[] {
  const needle = String(keyword ?? '')
    .trim()
    .toLowerCase();
  if (!needle) return [...subs];
  return subs.filter((s) => {
    const meta = getSubSessionStatusMeta(s.subStatus);
    const fields = [
      s.subLabel ?? '',
      s.title ?? '',
      s.taskPrompt ?? '',
      String(s.id ?? ''),
      getSubSessionShortId(String(s.id ?? '')),
      meta.label,
      meta.status,
    ];
    return fields.some((f) => f.toLowerCase().includes(needle));
  });
}
