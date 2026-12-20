import { storeToRefs } from 'pinia';
import { computed, unref, type MaybeRef, type Ref } from 'vue';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSpaceStore } from '@/stores/spaceStore';
import { getHostBridge, type TurnSummary, type TimelineBlockContent } from '@shared/bridge/hostBridge';
import { roleplayErrorMessage } from '@shared/bridge/protocol/errors';
import type { SpaceBranchResult } from '@shared/bridge/protocol/hostApi';
import type { HistoryBranchContext, HistoryBranchPreview, HistoryBranchProvenance } from '@features/session/utils/historyAnchor';
import { spaceBranchPreviewFromConfig } from '@features/roleplay/model/spaceBranch';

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
  spaceKind?: 'workbench' | 'roleplay' | 'serverCtrl' | 'multimedia';
  /** 独立空间分支不消费 coding 历史能力，单独声明。 */
  branchActions?: boolean;
  getSessionId?: () => string;
  getBranchContext?: (
    summary: TurnSummary | null,
    anchor: { id: string; kind: 'user' | 'assistant'; text: string; turnNumber: number }
  ) => HistoryBranchContext | null;
  getBranchPreview?: (context: HistoryBranchContext) => Promise<HistoryBranchPreview>;
  getBranchAnchor?: () => HistoryBranchProvenance | null;
  onBranchSuccess?: (result: SpaceBranchResult) => Promise<void>;
  onBranchReturn?: () => void;
}

/** 工作区数据源：直接转发 workspaceStore，渲染行为与既有链路一致。 */
export function useSpaceTimelineSource(): TimelineDataSource {
  const workspaceStore = useWorkspaceStore();
  const { timelineSummaries } = storeToRefs(workspaceStore);
  return {
    timelineSummaries,
    getBlockContents: (blockIds: string[]) => workspaceStore.getBlockContents(blockIds),
    historyActions: true,
    spaceKind: 'workbench',
  };
}

/** 角色扮演数据源可选注入项：摘要流与块回读均可由调用方提供。 */
export interface RoleplaySourceOptions {
  summaries?: MaybeRef<TurnSummary[]>;
  getBlockContents?: (blockIds: string[]) => Promise<BlockContentsResult>;
  branchActions?: boolean;
  getSessionId?: () => string;
  getBranchContext?: TimelineDataSource['getBranchContext'];
  getBranchPreview?: TimelineDataSource['getBranchPreview'];
  getBranchAnchor?: TimelineDataSource['getBranchAnchor'];
  onBranchSuccess?: TimelineDataSource['onBranchSuccess'];
  onBranchReturn?: TimelineDataSource['onBranchReturn'];
}

async function defaultBranchPreview(context: HistoryBranchContext): Promise<HistoryBranchPreview> {
  const response = await getHostBridge().getSpaceConfig(context.sessionId);
  if (!response.ok || !response.data) {
    const code = response.code === 'ROLEPLAY_CONFIG_REQUIRED' ? 'ROLEPLAY_BRANCH_UNCONFIGURED' : response.code;
    return { errorCode: code, errorMessage: response.message || roleplayErrorMessage(code, '分支失败') };
  }
  return spaceBranchPreviewFromConfig(response.data, context);
}

/** 角色扮演数据源：默认空集合，不写工作区字段、不触编码库写接口。 */
export function roleplayTimelineSource(options: RoleplaySourceOptions = {}): TimelineDataSource {
  const summaries = options.summaries ?? [];
  const readBlocks = options.getBlockContents ?? (async (): Promise<BlockContentsResult> => ({ items: {}, missing: [] }));
  return {
    timelineSummaries: computed(() => unref(summaries)),
    getBlockContents: (blockIds: string[]) => readBlocks(blockIds),
    historyActions: false,
    spaceKind: 'roleplay',
    branchActions: options.branchActions ?? true,
    getSessionId: options.getSessionId,
    getBranchContext: options.getBranchContext,
    getBranchPreview: options.getBranchPreview ?? defaultBranchPreview,
    getBranchAnchor:
      options.getBranchAnchor ??
      (() => {
        const space = useSpaceStore();
        return space.getBranchProvenance(space.activeSessionId);
      }),
    onBranchSuccess:
      options.onBranchSuccess ??
      (async (result) => {
        const space = useSpaceStore();
        space.switchSpace('roleplay');
        space.selectSpaceSession('roleplay', result.sessionId);
        await space.loadSpaceSessions('roleplay');
      }),
    onBranchReturn:
      options.onBranchReturn ??
      (() => {
        const space = useSpaceStore();
        const provenance = space.getBranchProvenance(space.activeSessionId);
        if (provenance?.sourceSessionId && !provenance.sourceDeleted) {
          space.selectSpaceSession('roleplay', provenance.sourceSessionId);
        }
      }),
  };
}
