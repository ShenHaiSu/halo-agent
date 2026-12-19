<template>
  <div class="grid grid-cols-2 gap-1.5">
    <n-button
      v-for="(m, i) in entries"
      :key="m.kind"
      size="small"
      :data-testid="`space-switch-${m.kind}`"
      :class="entries.length % 2 === 1 && i === entries.length - 1 ? 'col-span-2' : undefined"
      @click="emit('switch', m.kind)"
    >
      <component :is="m.icon" class="w-3.5 h-3.5" />
      {{ m.label }}
    </n-button>
  </div>
</template>
<script setup lang="ts">
import { computed } from 'vue';
import { switcherEntries, type SpaceKind } from './spaceMode';

const props = defineProps<{ current: SpaceKind }>();
const emit = defineEmits<{ (e: 'switch', kind: SpaceKind): void }>();
const entries = computed(() => switcherEntries(props.current));
</script>
