<template>
  <n-drawer
    v-model:show="ui.rightRailOpen"
    placement="right"
    :width="ui.rightRailWidth"
    :min-width="320"
    :max-width="720"
    resizable
    to="body"
    :mask-closable="true"
    :auto-focus="false"
    :trap-focus="false"
    :block-scroll="false"
    :native-scrollbar="false"
    :close-on-esc="true"
    content-class="right-rail-drawer"
    content-style="height:100%;min-height:0;display:flex;flex-direction:column;"
    :style="{ maxWidth: 'min(720px, 86vw)' }"
    @update:width="onWidth"
  >
    <n-drawer-content
      :title="drawerTitle"
      closable
      :native-scrollbar="false"
      body-content-style="padding:0;height:100%;min-height:0;display:flex;flex-direction:column;"
      class="right-rail-drawer-content"
      header-class="right-rail-drawer-header"
    >
      <template #header>
        <div class="right-rail-drawer-title" data-testid="right-rail-title" aria-live="polite">
          <span class="right-rail-drawer-title-text">{{ drawerTitle }}</span>
          <span v-if="drawerSub" class="right-rail-drawer-title-sub">{{ drawerSub }}</span>
        </div>
      </template>
      <div class="right-rail-root" data-testid="right-rail-drawer">
        <nav class="right-rail-tabs" aria-label="右侧栏切换">
          <n-tooltip v-for="t in tabs" :key="t.key" placement="left" :delay="400">
            <template #trigger>
              <button
                class="rail-tab"
                :class="{ 'is-active': ui.rightRailTab === t.key, 'is-missing-highlight': isMissingHighlight(t.key) }"
                :data-testid="`rail-tab-${t.key}`"
                :aria-current="ui.rightRailTab === t.key ? 'page' : undefined"
                :aria-label="t.label"
                @click="ui.rightRailTab = t.key"
              >
                <component :is="t.icon" class="w-[18px] h-[18px]" />
                <span v-if="t.badge" class="rail-badge">{{ t.badge }}</span>
              </button>
            </template>
            {{ t.label }}
          </n-tooltip>
        </nav>
        <section class="right-rail-content">
          <template v-if="isRoleplay">
            <CardConfigPanel v-if="ui.rightRailTab === 'roleplay-card'" />
            <WorldbookConfigPanel v-else-if="ui.rightRailTab === 'roleplay-worldbook'" />
            <EventConfigPanel v-else />
          </template>
          <PanelBoundary v-else>
            <GoalPanelContent v-if="ui.rightRailTab === 'goal'" mode="drawer" :readonly="isSubReadonly" />
            <SubSessionRailPanel v-else-if="ui.rightRailTab === 'subs'" />
            <HistoryTocPanel v-else />
          </PanelBoundary>
        </section>
      </div>
    </n-drawer-content>
  </n-drawer>
</template>
<script setup lang="ts">
/**
 * need20：Drawer 外壳 + icon rail + 内容路由 + watchSession 唯一挂载点。
 * 半透明遮罩 + mask-closable=true：点击遮罩即收起；也可右上角 X / 触发按钮 / Esc 收起。
 */
import { computed, onMounted, onUnmounted, ref, watch, type Component } from 'vue';
import { Target, ListTree, Bot } from 'lucide-vue-next';
import { useUiStore, type RightRailTab } from '@/stores/uiStore';
import { useGoalStore } from '@/stores/goalStore';
import { useSubSessionStore } from '@/stores/subSessionStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSpaceStore } from '@/stores/spaceStore';
import GoalPanelContent from '@features/session/components/GoalPanelContent.vue';
import HistoryTocPanel from '@features/session/components/HistoryTocPanel.vue';
import SubSessionRailPanel from './SubSessionRailPanel.vue';
import PanelBoundary from './PanelBoundary.vue';
import { getSubSessionStatusMeta } from '@shared/ui/subSessionStatus';
import { SPACE_SIDEBAR_TABS, type SidebarTabKey } from '@features/roleplay/components/SpaceSidebarTabs.vue';
import CardConfigPanel from '@features/roleplay/components/CardConfigPanel.vue';
import WorldbookConfigPanel from '@features/roleplay/components/WorldbookConfigPanel.vue';
import EventConfigPanel from '@features/roleplay/components/EventConfigPanel.vue';
import { haloEventBus } from '@shared/bridge/hostBridge';
import { missingConfigSections, type ConfigSectionKey } from '@features/roleplay/model/spaceConfig';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
const ui = useUiStore();
const goalStore = useGoalStore();
const sub = useSubSessionStore();
const ws = useWorkspaceStore();
const space = useSpaceStore();
const configStore = useSpaceConfigStore();
const isRoleplay = computed(() => space.activeSpaceKind === 'roleplay');
/** 右栏页签视图模型：coding 与 roleplay 共用同一渲染结构，key 取统一的 RightRailTab。 */
interface RailTab {
  key: RightRailTab;
  label: string;
  icon: Component;
  badge: string;
}
const isSubReadonly = computed(() => sub.mode === 'sub');
const isSubMode = computed(() => sub.mode === 'sub');
// 专属标题区：随页签同步切换，数据源=ui.rightRailTab（唯一真相）+ goal/sub 只读态
const subsRunningCount = computed(() => sub.subs.filter((s) => getSubSessionStatusMeta(s.subStatus).status === 'running').length);
/** 未完成分区 → roleplay tab 的角标映射，供右栏高亮提示。 */
const SECTION_TO_TAB: Record<ConfigSectionKey, SidebarTabKey> = {
  card: 'roleplay-card',
  worldbook: 'roleplay-worldbook',
  event: 'roleplay-event',
};
const TAB_TO_SECTION = Object.fromEntries(
  (Object.keys(SECTION_TO_TAB) as ConfigSectionKey[]).map((section) => [SECTION_TO_TAB[section], section])
) as Record<SidebarTabKey, ConfigSectionKey>;
const highlightedMissing = ref<Set<ConfigSectionKey>>(new Set());
function isMissingHighlight(key: RightRailTab): boolean {
  const section = TAB_TO_SECTION[key as SidebarTabKey];
  return section ? highlightedMissing.value.has(section) : false;
}
const drawerTitle = computed(() => {
  if (isRoleplay.value) {
    if (ui.rightRailTab === 'roleplay-card') return '角色卡';
    if (ui.rightRailTab === 'roleplay-worldbook') return '世界书';
    if (ui.rightRailTab === 'roleplay-event') return '事件';
    return '角色卡';
  }
  if (ui.rightRailTab === 'goal') return isSubReadonly.value ? '目标列表（只读）' : '目标列表';
  if (ui.rightRailTab === 'subs') return '子会话列表';
  return isSubMode.value ? '子会话目录' : '历史目录';
});
const drawerSub = computed(() => {
  if (isRoleplay.value) return '';
  if (ui.rightRailTab === 'goal') return goalStore.pct ? `${goalStore.pct}%` : '';
  if (ui.rightRailTab === 'subs') {
    const total = sub.subs.length;
    return total ? `共 ${total} · 运行中 ${subsRunningCount.value}` : '';
  }
  return '';
});
const codingTabs = computed<RailTab[]>(() => [
  { key: 'goal', label: `目标${goalStore.pct ? ` · ${goalStore.pct}%` : ''}`, icon: Target, badge: '' },
  { key: 'toc', label: '历史目录', icon: ListTree, badge: '' },
  { key: 'subs', label: '子会话列表', icon: Bot, badge: subsRunningCount.value > 0 ? String(subsRunningCount.value) : '' },
]);
const roleplayTabs = computed<RailTab[]>(() => {
  const missing = configStore.config ? missingConfigSections(configStore.config) : [];
  const missingSet = new Set(missing.map((section) => SECTION_TO_TAB[section]));
  return SPACE_SIDEBAR_TABS.map((tab) => ({ ...tab, badge: missingSet.has(tab.key) ? '!' : '' }));
});
const tabs = computed(() => (isRoleplay.value ? roleplayTabs.value : codingTabs.value));

function onWidth(w: number): void {
  ui.setWidth(w);
}

function refreshSubsList(): void {
  if (isRoleplay.value) return;
  const wsId = ws.activeWorkspaceId || '';
  const parentId = sub.mode === 'sub' ? sub.parentId || '' : ws.activeSessionId || '';
  if (wsId && parentId) void sub.refreshList(wsId, parentId);
}

let offConfigGate: (() => void) | null = null;
function onConfigIncomplete(payload: { missing?: ConfigSectionKey[] }): void {
  const missing = payload?.missing?.length
    ? payload.missing
    : configStore.config
      ? missingConfigSections(configStore.config)
      : (['card', 'worldbook', 'event'] as ConfigSectionKey[]);
  ui.open();
  if (isRoleplay.value && missing.length) ui.rightRailTab = SECTION_TO_TAB[missing[0]];
  highlightedMissing.value = new Set(missing);
}

onMounted(() => {
  goalStore.watchSession();
  sub.bindListEvents();
  offConfigGate = haloEventBus.on<{ missing?: ConfigSectionKey[] }>('roleplay:config-incomplete', onConfigIncomplete);
});
onUnmounted(() => {
  offConfigGate?.();
});

// roleplay 会话身份由独立 spaceStore 维护；切换 roleplay 会话时重载配置，绝不读 workspaceStore。
configStore.watchActiveSession(() => space.activeSessionId);

// 模式切换时归一页签：roleplay 三 tab 与 coding 三 tab 互斥，避免空内容区。
watch(
  () => space.activeSpaceKind,
  (kind) => {
    const isRpTab = ui.rightRailTab === 'roleplay-card' || ui.rightRailTab === 'roleplay-worldbook' || ui.rightRailTab === 'roleplay-event';
    if (kind === 'roleplay' && !isRpTab) ui.rightRailTab = 'roleplay-card';
    if (kind !== 'roleplay' && isRpTab) ui.rightRailTab = 'toc';
  }
);

watch(
  () => [ui.rightRailOpen, ui.rightRailTab] as const,
  ([open, tab]) => {
    if (isRoleplay.value) return;
    if (open && tab === 'goal') {
      const wsId = ws.activeWorkspaceId || '';
      const sessId = ws.activeSessionId || '';
      if (wsId && sessId) void goalStore.load(wsId, sessId);
    }
    if (open && tab === 'subs') refreshSubsList();
  }
);

watch(
  () => [ws.activeWorkspaceId, ws.activeSessionId] as const,
  () => {
    if (isRoleplay.value) return;
    if (ui.rightRailOpen && ui.rightRailTab === 'subs') refreshSubsList();
  }
);
</script>
<style scoped>
.right-rail-root {
  display: flex;
  flex: 1 1 auto;
  height: 100%;
  min-height: 0;
  max-height: 100%;
}
.right-rail-tabs {
  width: 48px;
  flex: 0 0 48px;
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 10px 6px;
  background: var(--bg-sidebar);
  border-right: 1px solid var(--border-subtle);
}
.right-rail-content {
  flex: 1 1 auto;
  min-width: 0;
  display: flex;
  flex-direction: column;
  min-height: 0;
  padding: 10px 10px 8px;
  overflow: hidden auto;
}
.rail-badge {
  position: absolute;
  top: 2px;
  right: 2px;
  min-width: 14px;
  height: 14px;
  padding: 0 3px;
  border-radius: 7px;
  background: var(--accent-primary);
  color: #fff;
  font-size: 10px;
  line-height: 14px;
  text-align: center;
}
/* need20 S2.3：rail 按钮强制正方形，避免被 flex 压扁 */
.right-rail-tabs .rail-tab {
  flex: 0 0 36px;
  width: 36px;
  height: 36px;
  margin: 0 auto;
}
.right-rail-tabs .rail-tab.is-missing-highlight {
  box-shadow: inset 0 0 0 2px var(--color-error);
}
/* 专属标题区：只用语义变量，明暗主题自动适配（:root / html.light） */
.right-rail-drawer-title {
  display: flex;
  align-items: baseline;
  gap: 8px;
  min-width: 0;
}
.right-rail-drawer-title-text {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.right-rail-drawer-title-sub {
  font-size: 11px;
  color: var(--text-secondary);
  font-family: var(--font-mono);
  white-space: nowrap;
}
:deep(.right-rail-drawer-header) {
  background: var(--bg-sidebar);
  border-bottom: 1px solid var(--border-subtle);
  color: var(--text-primary);
}
</style>
