<template>
  <KeepAlive :max="3">
    <div v-show="paneActive" :aria-hidden="paneActive ? undefined : 'true'" class="flex-1 min-h-0 min-w-0 flex flex-col">
      <SpaceBranchAnchorBar :provenance="branchAnchor" @return="onBranchReturn" />
      <TimelineView
        :is-empty="isEmpty"
        :show-jump-btn="!!t.showJump"
        :reading-window="!!t.readingWindow"
        :chat-width-mode="t.chatWidthMode"
        :need02-attr="t.need02Attr"
        :roleplay="dataSource.spaceKind === 'roleplay'"
        @ready="onReady"
        @user-menu="(e, item) => rowActions.onUserMenu(e, item)"
        @assistant-menu="(e, item) => rowActions.onAssistantMenu(e, item)"
        @link-click="t.onMarkdownLinkClick($event)"
        @retry="t.onRetryTurn()"
        @retry-pending="rowActions.onRetryPending()"
        @dismiss="t.onDismissError()"
        @menu-copy="t.menu.onMenuCopy()"
        @menu-copy-turn="t.menu.onMenuCopyTurn()"
        @menu-replay="t.menu.onMenuReplay()"
        @menu-branch="t.menu.onMenuBranch()"
        @menu-delete="t.menu.onMenuDelete()"
        @resume-replay="t.turn.resumePendingReplay()"
        @discard-replay="t.turn.discardPendingReplay()"
        @jump-latest="t.jumpToLatest()"
      />
      <SpaceBranchConfirmPanel
        :visible="t.menu.branchPanel.visible"
        :target="t.menu.branchPanel.target"
        :snapshot="t.menu.branchPanel.snapshot"
        :loading="t.menu.branchPanel.loading"
        :error="t.menu.branchPanel.error"
        :error-code="t.menu.branchPanel.errorCode"
        :disabled-reason="t.menu.branchPanel.disabledReason"
        @confirm="t.menu.onBranchConfirm()"
        @cancel="t.menu.closeBranchPanel()"
      />
    </div>
  </KeepAlive>
</template>

<script setup lang="ts">
import { computed, onUnmounted, reactive, ref } from 'vue';
import TimelineView from './TimelineView.vue';
import { useTimelineViewModel } from '../composables/useTimelineViewModel';
import { useSpaceTimelineSource, type TimelineDataSource } from '../composables/timelineDataSource';
import { renderHtmlSmart, renderStreamingText } from '@features/session/utils/markdownRender';
import { bindCodeCopyDelegation } from '@features/session/utils/codeCopyDelegation';
import { isP4SubOn, useP02Flags } from '@features/need02/utils/need02Flags';
import { provideTimelineScene } from '../composables/useTimelineScene';
import { useTimelineRowActions } from '../composables/useTimelineRowActions';
import { SpaceBranchAnchorBar, SpaceBranchConfirmPanel } from '@features/roleplay/components/spaceBranch';

const props = withDefaults(defineProps<{ dataSource?: TimelineDataSource }>(), {
  dataSource: () => useSpaceTimelineSource(),
});
const dataSource = props.dataSource;

/** 装配器：组装视图模型并提供，模板只做数据下发与事件转发。 */
const rawTimeline = useTimelineViewModel(dataSource);
const t = reactive(rawTimeline);
const summaryList = computed(() => dataSource.timelineSummaries.value ?? []);
const isEmpty = computed(() => summaryList.value.length === 0 && !t.stream.hasActiveTurn && !t.turn.activeTurn?.pendingUser);
const branchAnchor = computed(() => dataSource.getBranchAnchor?.() ?? null);
function onBranchReturn(): void {
  dataSource.onBranchReturn?.();
}

/** 渲染开关一次快照（后续只读）。 */
const renderGate = useP02Flags();

function renderHtml(s: string): string {
  return renderHtmlSmart(s, isP4SubOn('md'));
}

const rowActions = useTimelineRowActions({
  menu: rawTimeline.menu,
  retryTurn: () => {
    void rawTimeline.onRetryTurn();
  },
  allowHistory: dataSource.historyActions !== false,
  allowBranch: dataSource.branchActions === true ? true : undefined,
  getSessionId: dataSource.getSessionId,
  getBranchContext: dataSource.getBranchContext,
  findSummary: (turnId: string) => summaryList.value.find((s) => String(s.turnId) === String(turnId)) ?? null,
  getBlockMarkdown: async (blockId: string) => {
    try {
      const { items } = await dataSource.getBlockContents([blockId]);
      const block = items[blockId];
      return String(block?.markdown || block?.preview || '');
    } catch {
      return '';
    }
  },
});

provideTimelineScene(t, {
  renderHtml,
  renderStream: renderStreamingText,
  summaryList,
  singleProcess: renderGate.singleProcess,
});

const paneActive = ref(true);
t.setPaneVisible(true);
// 硬切：会话切换直接替换 timelineItems，不挂骨架遮罩 / rAF 采样 / 淡出。
let unbindCopy: (() => void) | null = null;
function onReady(el: HTMLElement | null): void {
  unbindCopy?.();
  unbindCopy = null;
  if (el) unbindCopy = bindCodeCopyDelegation(el);
  t.attachContainer(el);
}
onUnmounted(() => unbindCopy?.());
</script>
