import { storeToRefs } from 'pinia';
import { computed, unref, type MaybeRef, type Ref } from 'vue';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import type { TurnSummary, TimelineBlockContent } from '@shared/bridge/hostBridge';

/** 块内容回读结果：与 workspaceStore.getBlockContents 同形。 */
export type BlockContentsResult = {
  items: Record<string, TimelineBlockContent>;
  missing: string[];
};

/** 时间线渲染数据源：摘要流 + 块回读，附历史操作能力声明。 */
export interface TimelineDataSource {
  /** 响应式只读摘要流，形状对齐 workspaceStore.timelineSummaries。 */
  timelineSummaries: Readonly<Ref<TurnSummary[]>>;
  getBlockContents(blockIds: string[]): Promise<BlockContentsResult>;
  /** 是否允许历史重放/分支；缺省视为允许，保持存量行为。 */
  historyActions?: boolean;
}

/** 工作区数据源：直接转发 workspaceStore，渲染行为与既有链路一致。 */
export function useSpaceTimelineSource(): TimelineDataSource {
  const workspaceStore = useWorkspaceStore();
  const { timelineSummaries } = storeToRefs(workspaceStore);
  return {
    timelineSummaries,
    getBlockContents: (blockIds: string[]) => workspaceStore.getBlockContents(blockIds),
    historyActions: true,
  };
}

/** 角色扮演数据源可选注入项：摘要流与块回读均可由调用方提供。 */
export interface RoleplaySourceOptions {
  summaries?: MaybeRef<TurnSummary[]>;
  getBlockContents?: (blockIds: string[]) => Promise<BlockContentsResult>;
}

/** 角色扮演数据源：默认空集合，不写工作区字段、不触编码库写接口。 */
export function roleplayTimelineSource(options: RoleplaySourceOptions = {}): TimelineDataSource {
  const summaries = options.summaries ?? [];
  const readBlocks = options.getBlockContents ?? (async (): Promise<BlockContentsResult> => ({ items: {}, missing: [] }));
  return {
    timelineSummaries: computed(() => unref(summaries)),
    getBlockContents: (blockIds: string[]) => readBlocks(blockIds),
    historyActions: false,
  };
}
