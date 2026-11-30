<template>
  <div class="caps-lock-hint-slot h-4" aria-live="polite" role="status">
    <span v-if="show" class="flex items-center gap-1 text-[11px] leading-4 text-amber-400" data-testid="caps-lock-hint">
      <ArrowBigUp class="h-3 w-3 shrink-0" />
      {{ CAPS_LOCK_HINT_TEXT }}
    </span>
  </div>
</template>
<script setup lang="ts">
import { ArrowBigUp } from 'lucide-vue-next';
import { CAPS_LOCK_HINT_TEXT } from '../composables/useCapsLock';

defineProps<{ show: boolean }>();
</script>
