import { ref, watch } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type { TurnSummary } from '@shared/bridge/hostBridge';
import { useSpaceStore } from '@/stores/spaceStore';
import type { BlockContentsResult } from '@features/agent/composables/timelineDataSource';

/** 角色扮演时间线只使用独立会话 ID，空 workspace 参数沿用发送路由约定。 */
export function useRoleplayTimeline() {
  const space = useSpaceStore();
  const summaries = ref<TurnSummary[]>([]);
  let serial = 0;

  async function reload(): Promise<void> {
    const sessionId = space.activeSessionId;
    const current = ++serial;
    if (!sessionId) {
      summaries.value = [];
      return;
    }
    try {
      const response = await getHostBridge().getTimelineSummary('', sessionId);
      if (current !== serial || space.activeSessionId !== sessionId) return;
      summaries.value = response.ok && response.data ? response.data : [];
    } catch (error) {
      if (current === serial) summaries.value = [];
      console.warn('[roleplayTimeline] getTimelineSummary failed:', error);
    }
  }

  async function getBlockContents(blockIds: string[]): Promise<BlockContentsResult> {
    const sessionId = space.activeSessionId;
    if (!sessionId) return { items: {}, missing: [...blockIds] };
    try {
      const response = await getHostBridge().getBlockContents('', sessionId, blockIds);
      if (!response.ok || !response.data) return { items: {}, missing: [...blockIds] };
      return { items: response.data.items || {}, missing: response.data.missing || [] };
    } catch (error) {
      console.warn('[roleplayTimeline] getBlockContents failed:', error);
      return { items: {}, missing: [...blockIds] };
    }
  }

  watch(
    () => space.activeSessionId,
    () => {
      void reload();
    },
    { immediate: true }
  );

  return { summaries, getBlockContents, reload };
}
