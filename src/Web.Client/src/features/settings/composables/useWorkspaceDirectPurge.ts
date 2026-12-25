import { computed, onUnmounted, ref } from 'vue';
import { useWorkspaceRemoval } from '@features/workspace/composables/useWorkspaceRemoval';

const ARM_WINDOW_MS = 3000;

/** 设置页工作区双击彻底删除：3 秒内再次点击同一目标才执行，切换目标只重新 arm。 */
export function useWorkspaceDirectPurge() {
  const removal = useWorkspaceRemoval();
  const armedId = ref<string | null>(null);
  const busy = computed(() => removal.busy.value);
  let timer: ReturnType<typeof setTimeout> | null = null;

  function cancel(): void {
    armedId.value = null;
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
  }

  function arm(workspaceId: string): void {
    cancel();
    armedId.value = workspaceId;
    timer = setTimeout(() => {
      armedId.value = null;
      timer = null;
    }, ARM_WINDOW_MS);
  }

  async function handleClick(workspaceId: string): Promise<boolean> {
    if (busy.value || !workspaceId.trim()) return false;
    if (armedId.value !== workspaceId) {
      arm(workspaceId);
      return false;
    }
    cancel();
    return removal.purgeWorkspaceDirect(workspaceId);
  }

  onUnmounted(cancel);

  return { armedId, busy, canRemove: removal.canRemoveWorkspace, handleClick, cancel };
}
