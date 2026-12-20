<template>
  <div class="flex-1 min-h-0 flex flex-col bg-app overflow-hidden relative" data-testid="roleplay-workspace-view">
    <MessageTimeline :data-source="timelineSource" />
    <AgentComposer :options="composerOptions" />
    <RightRailTrigger />
    <RightRailDrawer />
  </div>
</template>

<script setup lang="ts">
import { onMounted } from 'vue';
import MessageTimeline from '@features/agent/components/MessageTimeline.vue';
import AgentComposer from '@features/agent/components/AgentComposer.vue';
import RightRailTrigger from '@features/shell/components/RightRailTrigger.vue';
import RightRailDrawer from '@features/shell/components/RightRailDrawer.vue';
import { createTimelineNav, provideTimelineNav } from '@features/agent/composables/useTimelineNav';
import { roleplayTimelineSource } from '@features/agent/composables/timelineDataSource';
import { roleplayComposerOptions } from '@features/agent/composables/composerOptions';
import { useRoleplayTimeline } from '@features/roleplay/composables/useRoleplayTimeline';
import { useSpaceStore } from '@/stores/spaceStore';

const space = useSpaceStore();
const nav = createTimelineNav();
provideTimelineNav(nav);
const timeline = useRoleplayTimeline();
const composerOptions = roleplayComposerOptions();

const timelineSource = roleplayTimelineSource({
  summaries: timeline.summaries,
  getBlockContents: timeline.getBlockContents,
  getSessionId: () => space.activeSessionId,
  getBranchContext: (_summary, anchor) => {
    const row = space.sessionsByKind.roleplay.find((item) => item.sessionId === space.activeSessionId);
    return {
      sessionId: space.activeSessionId,
      anchorMessageId: anchor.id,
      anchorText: anchor.text,
      turnNumber: anchor.turnNumber,
      title: row?.title || '',
      setupComplete: row?.setupComplete,
      provenance: space.getBranchProvenance(space.activeSessionId),
    };
  },
});

onMounted(() => {
  void space.loadSpaceSessions('roleplay');
});
</script>
