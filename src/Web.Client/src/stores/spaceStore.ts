import { defineStore } from 'pinia';
import { ref } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type { SpaceInstanceDto } from '@shared/bridge/protocol/hostApi';
import type { SpaceKind } from '@features/shell/space/spaceMode';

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

  /** 仅切换当前模式；不触碰 workspaceStore 的任何选中态。 */
  function switchSpace(kind: SpaceKind): void {
    activeSpaceKind.value = kind;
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
    } catch (e) {
      console.warn('[spaceStore] loadSpaceSessions failed:', e);
    }
  }

  return {
    activeSpaceKind,
    activeSessionId,
    lastSelectedByKind,
    sessionsByKind,
    switchSpace,
    selectSpaceSession,
    loadSpaceSessions,
  };
});
