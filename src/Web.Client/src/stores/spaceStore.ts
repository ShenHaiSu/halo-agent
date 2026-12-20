import { defineStore } from 'pinia';
import { ref } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type { SpaceBranchResult, SpaceInstanceDto } from '@shared/bridge/protocol/hostApi';
import type { SpaceKind } from '@features/shell/space/spaceMode';
import {
  branchDepthInText,
  parseHistoryBranchProvenance,
  type HistoryBranchContext,
  type HistoryBranchProvenance,
} from '@features/session/utils/historyAnchor';

const PROVENANCE_STORAGE_KEY = 'halo-roleplay-branch-provenance';
type ProvenanceMap = Record<string, HistoryBranchProvenance>;

function readProvenanceCache(): ProvenanceMap {
  try {
    if (typeof localStorage === 'undefined') return {};
    const raw = localStorage.getItem(PROVENANCE_STORAGE_KEY);
    if (!raw) return {};
    const parsed: unknown = JSON.parse(raw);
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {};
    const result: ProvenanceMap = {};
    for (const [id, value] of Object.entries(parsed)) {
      const provenance = parseHistoryBranchProvenance(value);
      if (provenance) result[id] = provenance;
    }
    return result;
  } catch (error) {
    console.warn('[spaceStore] provenance cache read failed:', error);
    return {};
  }
}

function writeProvenanceCache(value: ProvenanceMap): void {
  try {
    if (typeof localStorage !== 'undefined') localStorage.setItem(PROVENANCE_STORAGE_KEY, JSON.stringify(value));
  } catch (error) {
    console.warn('[spaceStore] provenance cache write failed:', error);
  }
}

function rowProvenance(row: SpaceInstanceDto, cached: HistoryBranchProvenance | null): HistoryBranchProvenance | null {
  const record = row as unknown as Record<string, unknown>;
  const anchorSnapshotId =
    typeof record.branchAnchorSnapshotId === 'string'
      ? record.branchAnchorSnapshotId
      : typeof record.branch_anchor_snapshot_id === 'string'
        ? record.branch_anchor_snapshot_id
        : null;
  const hasProvenanceField = ['branchSource', 'branchSourceJson', 'branch_source_json', 'provenance'].some((key) => key in record);
  const titleMarker = String(row.title || '').includes(':branch:');
  if (!hasProvenanceField && !anchorSnapshotId && !titleMarker) return cached;
  const fallback: HistoryBranchProvenance = cached || {
    sourceSessionId: null,
    sourceSessionTitle: null,
    sourceDeleted: false,
    anchorSnapshotId,
    branchDepth: Math.max(1, branchDepthInText(row.title || '')),
  };
  const raw = hasProvenanceField
    ? ['branchSource', 'branchSourceJson', 'branch_source_json', 'provenance'].find((key) => key in record)
    : null;
  const value = raw ? record[raw] : { anchorSnapshotId };
  if (!raw && titleMarker) return fallback;
  if ((value === null || value === 'null' || value === undefined) && (anchorSnapshotId || titleMarker)) {
    return parseHistoryBranchProvenance(null, fallback);
  }
  return parseHistoryBranchProvenance(value, fallback) || fallback;
}

/** 模式壳独立会话 store：roleplay 会话身份与 coding 工作区彻底隔离。 */
export const useSpaceStore = defineStore('space', () => {
  const activeSpaceKind = ref<SpaceKind>('workbench');
  const activeSessionId = ref<string>('');
  const lastSelectedByKind = ref<Record<SpaceKind, string>>({
    workbench: '',
    roleplay: '',
    serverCtrl: '',
    multimedia: '',
  });
  const sessionsByKind = ref<Record<SpaceKind, SpaceInstanceDto[]>>({
    workbench: [],
    roleplay: [],
    serverCtrl: [],
    multimedia: [],
  });
  const branchProvenanceBySession = ref<ProvenanceMap>(readProvenanceCache());

  function getBranchProvenance(sessionId: string): HistoryBranchProvenance | null {
    return branchProvenanceBySession.value[sessionId] || null;
  }

  function saveBranchProvenance(sessionId: string, provenance: HistoryBranchProvenance): void {
    if (!sessionId) return;
    branchProvenanceBySession.value = { ...branchProvenanceBySession.value, [sessionId]: provenance };
    writeProvenanceCache(branchProvenanceBySession.value);
  }

  function rememberBranchResult(result: SpaceBranchResult, source?: HistoryBranchContext): void {
    const sourceProvenance = source?.provenance || getBranchProvenance(source?.sessionId || '');
    const sourceTitle = source?.title || sourceProvenance?.sourceSessionTitle || null;
    const depth = Math.max(1, (sourceProvenance?.branchDepth || branchDepthInText(sourceTitle || '') || 0) + 1);
    saveBranchProvenance(result.sessionId, {
      sourceSessionId: result.sourceSessionId || source?.sessionId || null,
      sourceSessionTitle: sourceTitle,
      sourceDeleted: false,
      anchorMessageId: source?.anchorMessageId || null,
      anchorSnapshotId: result.anchorSnapshotId || null,
      anchorTurnId: result.anchorTurnId || null,
      anchorTurnNumber: source?.turnNumber || null,
      branchDepth: depth,
      marker: `:branch:${result.sessionId}`,
      frozenAtUtc: result.frozenAtUtc || null,
      snapshotCount: result.snapshotCount,
    });
  }

  /** 仅切换当前模式；不触碰 workspaceStore 的任何选中态。 */
  function switchSpace(kind: SpaceKind): void {
    activeSpaceKind.value = kind;
  }

  /** 新建角色扮演会话：经桥调用 createSpaceSession，成功后刷新列表并自动选中新会话。 */
  async function createRoleplaySession(): Promise<string | null> {
    try {
      const res = await getHostBridge().createSpaceSession({ title: '新角色扮演空间' });
      if (!res.ok || !res.data) {
        console.warn('[spaceStore] createRoleplaySession rejected:', res.code ?? res.message);
        return null;
      }
      const newId = res.data.sessionId;
      await loadSpaceSessions('roleplay');
      selectSpaceSession('roleplay', newId);
      return newId;
    } catch (e) {
      console.warn('[spaceStore] createRoleplaySession failed:', e);
      return null;
    }
  }

  /** 各模式独立记忆选中项；仅 roleplay 同步会话身份。 */
  function selectSpaceSession(kind: SpaceKind, id: string): void {
    lastSelectedByKind.value[kind] = id;
    if (kind === 'roleplay') activeSessionId.value = id;
  }

  /** 拉取空间实例列表：仅 roleplay 保留 rp_* 行，其余模式恒空。 */
  async function loadSpaceSessions(kind: SpaceKind): Promise<void> {
    try {
      const res = await getHostBridge().listSpaceSessions();
      const rows = (res.data ?? []).filter((row) => row.sessionId.startsWith('rp_'));
      sessionsByKind.value[kind] = kind === 'roleplay' ? rows : [];
      if (kind === 'roleplay') {
        const next = { ...branchProvenanceBySession.value };
        for (const row of rows) {
          const provenance = rowProvenance(row, next[row.sessionId] || null);
          if (provenance) next[row.sessionId] = provenance;
        }
        branchProvenanceBySession.value = next;
        writeProvenanceCache(next);
      }
    } catch (e) {
      console.warn('[spaceStore] loadSpaceSessions failed:', e);
    }
  }

  return {
    activeSpaceKind,
    activeSessionId,
    lastSelectedByKind,
    sessionsByKind,
    branchProvenanceBySession,
    getBranchProvenance,
    saveBranchProvenance,
    rememberBranchResult,
    switchSpace,
    createRoleplaySession,
    selectSpaceSession,
    loadSpaceSessions,
  };
});
