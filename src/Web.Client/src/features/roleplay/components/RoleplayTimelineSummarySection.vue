<template>
  <section v-if="summaries.length > 0 || pending" class="roleplay-timeline-summary" data-testid="roleplay-timeline-summary">
    <article v-for="turn in summaries" :key="turn.turnId" class="roleplay-timeline-turn" :data-turn-key="turn.turnId">
      <div
        class="roleplay-timeline-message roleplay-timeline-user"
        data-testid="roleplay-user-message"
        role="button"
        tabindex="0"
        @contextmenu.prevent="emit('user-menu', $event, turn.turnId)"
      >
        {{ turn.userContent || turn.userPreview }}
      </div>
      <div
        class="roleplay-timeline-message roleplay-timeline-assistant"
        data-testid="roleplay-assistant-message"
        role="button"
        tabindex="0"
        @contextmenu.prevent="emit('assistant-menu', $event, turn.turnId)"
      >
        {{ turn.finalContent || turn.finalPreview }}
      </div>
      <div v-if="turn.status === 'error'" class="roleplay-timeline-error" data-testid="roleplay-turn-error">
        {{ turn.errorMessage || turn.errorCode || '本回合未完成' }}
      </div>
    </article>
    <div
      v-if="pending"
      class="roleplay-timeline-message roleplay-timeline-user"
      data-testid="roleplay-pending-message"
      role="button"
      tabindex="0"
      @contextmenu.prevent="emit('user-menu', $event, pendingKey)"
    >
      {{ pending.content }}
    </div>
  </section>
</template>

<script setup lang="ts">
import { computed } from 'vue';
import type { TurnSummary } from '@shared/bridge/hostBridge';
import type { PendingUser } from '@features/session/utils/pendingUser';

defineOptions({ inheritAttrs: false });
const props = withDefaults(defineProps<{ summaries: TurnSummary[]; pending?: PendingUser | null }>(), { pending: null });
const emit = defineEmits<{
  (e: 'user-menu', ev: MouseEvent, turnId: string): void;
  (e: 'assistant-menu', ev: MouseEvent, turnId: string): void;
  (e: 'retry-pending'): void;
  (e: 'retry-terminal'): void;
  (e: 'copy-terminal-error', payload: { code: string; message: string; httpStatus?: number | null; requestId: string }): void;
}>();
const pendingKey = computed(() => String(props.pending?.requestId || props.pending?.key || 'pending'));
</script>

<style scoped>
.roleplay-timeline-summary {
  display: grid;
  gap: 12px;
}
.roleplay-timeline-turn {
  display: grid;
  gap: 8px;
}
.roleplay-timeline-message {
  padding: 10px 12px;
  border-radius: 8px;
  white-space: pre-wrap;
  word-break: break-word;
  line-height: 1.65;
  font-size: 13px;
}
.roleplay-timeline-user {
  background: var(--bg-elevated, #f1f5f9);
  color: var(--text-primary, #0f172a);
}
.roleplay-timeline-assistant {
  border: 1px solid var(--border-subtle, #e2e8f0);
  background: var(--bg-surface, #ffffff);
  color: var(--text-primary, #0f172a);
}
.roleplay-timeline-error {
  color: var(--color-error, #dc2626);
  font-size: 12px;
}
</style>
