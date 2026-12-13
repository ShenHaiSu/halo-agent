import type { WorkspaceDatabaseStorageDetail, WorkspaceInfo } from '@shared/bridge/hostBridge';

/** 默认展示的占用前几名；超出部分由调用方决定是否展开。 */
export const TOP_WORKSPACE_COUNT = 3;

function toNumber(value: unknown): number {
  const n = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(n) && n > 0 ? n : 0;
}

/** 磁盘占用口径：物理库 + 备份 + WAL + SHM（不含 temp，temp 是残留临时文件非稳定占用）。 */
export function occupancyBytes(d: WorkspaceDatabaseStorageDetail): number {
  return toNumber(d.physicalBytes) + toNumber(d.backupBytes) + toNumber(d.walBytes) + toNumber(d.shmBytes);
}

/** 降序排序：未测量行沉底；占用相同按 workspaceId 升序；返回新数组，不改入参。 */
export function sortWorkspaceStorageByOccupancy(details: WorkspaceDatabaseStorageDetail[]): WorkspaceDatabaseStorageDetail[] {
  return [...details].sort((a, b) => {
    if (a.measured !== b.measured) return a.measured ? -1 : 1;
    const diff = occupancyBytes(b) - occupancyBytes(a);
    return diff !== 0 ? diff : a.workspaceId.localeCompare(b.workspaceId);
  });
}

/** 名称映射：id → displayName（displayName 为空回退 alias || name，再空回退 id）。 */
export function buildWorkspaceDisplayNameMap(workspaces: WorkspaceInfo[]): Map<string, string> {
  const map = new Map<string, string>();
  for (const w of workspaces) {
    const name = (w.displayName || w.alias || w.name || w.id).trim();
    map.set(w.id, name);
  }
  return map;
}

/** 展示名：优先查映射，未命中回退 workspaceId 本身。 */
export function displayNameOf(id: string, nameMap: Map<string, string>): string {
  return nameMap.get(id) || id;
}

/** 搜索过滤：名称 + id 子串、大小写不敏感、trim；只删项不改相对序；空 query 返回同内容新数组。 */
export function filterWorkspaceStorage(
  details: WorkspaceDatabaseStorageDetail[],
  query: string,
  nameMap: Map<string, string>
): WorkspaceDatabaseStorageDetail[] {
  const q = query.trim().toLowerCase();
  if (!q) return [...details];
  return details.filter((d) => displayNameOf(d.workspaceId, nameMap).toLowerCase().includes(q) || d.workspaceId.toLowerCase().includes(q));
}

/** 展示裁剪：有 query → 全部命中；无 query → expanded ? 全量 : 前 TOP_WORKSPACE_COUNT 名。 */
export function selectVisibleWorkspaceStorage(
  details: WorkspaceDatabaseStorageDetail[],
  query: string,
  nameMap: Map<string, string>,
  expanded: boolean
): WorkspaceDatabaseStorageDetail[] {
  const matched = filterWorkspaceStorage(details, query, nameMap);
  if (matched.length <= TOP_WORKSPACE_COUNT) return matched;
  return expanded || query.trim() ? matched : matched.slice(0, TOP_WORKSPACE_COUNT);
}
