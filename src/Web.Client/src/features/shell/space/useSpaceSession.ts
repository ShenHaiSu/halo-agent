import { ref, watch } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import { useSpaceStore } from '@/stores/spaceStore';
import type { SpaceKind } from '@features/shell/space/spaceMode';
import type { SpaceConfigDto } from '@shared/bridge/protocol/hostApi';

/** 本地配置草稿：从宿主配置派生、可由配置面板编辑的视图态。 */
export interface SpaceConfigDraft {
  activeCardId: string | null;
  worldbookOrder: string[];
  setupComplete: boolean;
  stateJson: string;
}

/** 前端会话视图对象：只承载展示/编辑态，不写任何 workspace store。 */
export interface SpaceSession {
  kind: SpaceKind;
  id: string;
  config: SpaceConfigDto | null;
  draft: SpaceConfigDraft | null;
}

/** 从宿主配置派生一份可编辑草稿（纯值拷贝，隔离宿主对象）。 */
function draftFromConfig(config: SpaceConfigDto | null): SpaceConfigDraft | null {
  if (!config) return null;
  return {
    activeCardId: config.activeCardId ?? null,
    worldbookOrder: [...config.worldbookOrder],
    setupComplete: config.setupComplete,
    stateJson: config.stateJson,
  };
}

/** 本地会话工厂（业务名，与桥方法同名但经命名空间调用，不冲突）：绝不写 workspace store。 */
export function createSpaceSession(kind: SpaceKind, id: string, config: SpaceConfigDto | null = null): SpaceSession {
  return { kind, id, config, draft: draftFromConfig(config) };
}

/** 跟随 activeSessionId 切换：同步清空旧草稿 + 异步重载配置，防 A 会话状态残留到 B。 */
export function useSpaceSession() {
  const spaceStore = useSpaceStore();
  const session = ref<SpaceSession | null>(null);

  async function reload(): Promise<void> {
    const id = spaceStore.activeSessionId;
    if (!id) {
      session.value = null;
      return;
    }
    try {
      const res = await getHostBridge().getSpaceConfig(id);
      const config = res.ok && res.data ? res.data : null;
      session.value = createSpaceSession('roleplay', id, config);
    } catch (e) {
      console.warn('[useSpaceSession] getSpaceConfig failed:', e);
      session.value = createSpaceSession('roleplay', id, null);
    }
  }

  watch(
    () => spaceStore.activeSessionId,
    () => {
      if (session.value) session.value.draft = null;
      void reload();
    },
    { flush: 'sync' }
  );

  return { session, reload };
}
