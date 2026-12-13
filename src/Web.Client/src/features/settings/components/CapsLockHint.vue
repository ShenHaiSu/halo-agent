<template>
  <span
    v-if="show"
    class="flex items-center gap-1 text-[11px] leading-4 text-amber-400"
    aria-live="polite"
    role="status"
    data-testid="caps-lock-hint"
  >
    <ArrowBigUp class="h-3 w-3 shrink-0" />
    {{ CAPS_LOCK_HINT_TEXT }}
  </span>
</template>
<script setup lang="ts">
import { ArrowBigUp } from 'lucide-vue-next';
import { CAPS_LOCK_HINT_TEXT } from '../composables/useCapsLock';

defineProps<{ show: boolean }>();
</script>
