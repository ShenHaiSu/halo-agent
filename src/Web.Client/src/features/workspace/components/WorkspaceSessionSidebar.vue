<template>
  <div class="h-full flex flex-col overflow-hidden bg-sidebar">
    <div class="shrink-0 px-2.5 pt-2.5">
      <SpaceSwitcherGrid :current="spaceStore.activeSpaceKind" @switch="spaceStore.switchSpace($event)" />
    </div>
    <div class="flex-1 min-h-0">
      <SidebarView
        v-if="spaceStore.activeSpaceKind === 'workbench'"
        :workspaces="s.workspaces"
        :active-workspace="s.activeWorkspace"
        :active-workspace-id="s.activeWorkspaceId"
        :show-popover="s.showWorkspacePopover"
        :search-query="s.searchQuery"
        :pinned="s.pinnedSessions"
        :unpinned="s.unpinnedSessions"
        :total-count="s.sessions.length"
        :active-session-id="s.activeSessionId"
        :editing-id="s.editingSessionId"
        :draft="s.editingTitleDraft"
        :armed-id="s.pendingDeleteSessionId"
        :deleting-id="s.deletingSessionId"
        :can-delete-session="s.canDeleteSession"
        :can-remove-workspace="removal.canRemoveWorkspace"
        :menu-id="s.openMenuSessionId"
        :now-tick="s.nowTick"
        :running-ids="s.runningIds"
        :generating-ids="s.generatingIds"
        :ask-ids="s.askPendingIds"
        :editing-workspace-id="s.editingWorkspaceId"
        :workspace-draft="s.editingWorkspaceDraft"
        @update:popover="s.setPopover($event)"
        @update:search="s.setSearchQuery($event)"
        @update:draft="s.setDraft($event)"
        @select-workspace="s.handleSelectWorkspace($event)"
        @open-explorer="s.handleOpenWorkspaceExplorer($event)"
        @request-remove-workspace="removal.requestRemoval($event)"
        @add-workspace="s.handleAddNewWorkspace()"
        @rename-workspace-start="s.startWorkspaceRename($event)"
        @update:workspace-draft="s.setWorkspaceDraft($event)"
        @rename-workspace-save="s.handleSaveWorkspaceAlias($event)"
        @rename-workspace-cancel="s.cancelWorkspaceRename()"
        @create-session="s.handleCreateNewSession()"
        @select-session="s.handleSelectSession($event)"
        @delete-session="s.handleDeleteBtnClick($event)"
        @menu="(open, id) => s.onDropdownShowChange(open, id)"
        @menu-select="(key, sess) => s.handleSessionMenuSelect(key, sess)"
        @rename-start="s.startInlineRename($event)"
        @rename-save="s.handleSaveRename($event)"
        @open-active-folder="s.handleOpenActiveWorkspaceFolder()"
      />
      <div
        v-else-if="spaceStore.activeSpaceKind === 'roleplay'"
        class="h-full flex flex-col border-r border-subtle p-2.5 overflow-hidden select-none"
      >
        <div class="shrink-0 text-[11px] font-semibold text-secondary uppercase tracking-wider px-1.5 py-1">
          角色扮演空间 ({{ roleplaySessions.length }})
        </div>
        <n-button size="small" class="w-full mb-2" :data-testid="`roleplay-new-space`" @click="createNewRoleplaySession">
          <Plus class="w-3.5 h-3.5" />
          <span>新建空间</span>
        </n-button>
        <div class="flex-1 min-h-0 overflow-y-auto space-y-1">
          <div
            v-for="sess in roleplaySessions"
            :key="sess.sessionId"
            class="flex items-center gap-2 p-2 rounded-md cursor-pointer transition-colors border"
            :class="
              sess.sessionId === spaceStore.activeSessionId
                ? 'bg-elevated border-accent/40 text-primary'
                : 'border-transparent hover:bg-surface text-secondary hover:text-primary'
            "
            :data-testid="`roleplay-session-${sess.sessionId}`"
            @click="spaceStore.selectSpaceSession('roleplay', sess.sessionId)"
          >
            <Drama class="w-4 h-4 text-accent shrink-0" />
            <span class="text-xs font-medium truncate flex-1 min-w-0">{{ sess.title || '未命名空间' }}</span>
            <n-tag v-if="sess.setupComplete" size="tiny" type="success" :bordered="false">已就绪</n-tag>
            <n-tag v-else size="tiny" type="warning" :bordered="false">待配置</n-tag>
          </div>
          <div v-if="roleplaySessions.length === 0" class="p-4 text-center text-secondary text-xs">暂无角色扮演空间</div>
        </div>
      </div>
      <div v-else class="h-full flex items-center justify-center border-r border-subtle text-xs text-secondary">该模式暂未开放</div>
    </div>
    <WorkspaceRemovalDialog
      :open="removal.dialogOpen"
      :workspace="removal.targetWorkspace"
      :can-remove="removal.canRemoveWorkspace"
      :busy="removal.busy"
      @cancel="removal.cancelRemoval()"
      @confirm="(mode, text) => removal.confirmRemoval(mode, text)"
    />
  </div>
</template>
<script setup lang="ts">
import { computed, reactive } from 'vue';
import { useMessage } from 'naive-ui';
import { Drama, Plus } from 'lucide-vue-next';
import SidebarView from './SidebarView.vue';
import WorkspaceRemovalDialog from './WorkspaceRemovalDialog.vue';
import SpaceSwitcherGrid from '@features/shell/space/SpaceSwitcherGrid.vue';
import { useSessionList } from '../composables/useSessionList';
import { useWorkspaceRemoval } from '../composables/useWorkspaceRemoval';
import { useSpaceStore } from '@/stores/spaceStore';

const s = reactive(useSessionList());
const removal = reactive(useWorkspaceRemoval());
const spaceStore = useSpaceStore();
const message = useMessage();
const roleplaySessions = computed(() => spaceStore.sessionsByKind?.roleplay ?? []);

async function createNewRoleplaySession(): Promise<void> {
  const id = await spaceStore.createRoleplaySession();
  if (id) message.success('已新建角色扮演空间');
  else message.error('新建空间失败：宿主桥方法不可用或桥接未连接');
}
</script>
