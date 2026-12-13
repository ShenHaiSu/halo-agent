<template>
  <n-form label-placement="left" label-width="110px" size="small" :show-feedback="true">
    <n-form-item label="总开关" :feedback="isDirty('subAgentEnabled') ? '已修改未保存' : undefined">
      <n-space :wrap="false" align="center">
        <n-switch
          :value="cfg.subAgentEnabled"
          data-testid="agent-sub-enabled"
          aria-label="启用子代理"
          @update:value="(v: boolean) => emit('bool', 'subAgentEnabled', v)"
        />
        <n-button
          size="tiny"
          quaternary
          circle
          aria-label="恢复总开关默认"
          title="恢复总开关默认"
          data-testid="agent-sub-reset-enabled"
          @click="emit('reset', 'subEnabled')"
        >
          <template #icon><RotateCcw :size="13" /></template>
        </n-button>
      </n-space>
    </n-form-item>
  </n-form>

  <n-divider title-placement="left" style="font-size: 12px; margin: 8px 0">容量</n-divider>

  <n-form label-placement="left" label-width="110px" size="small" :show-feedback="true" :disabled="!cfg.subAgentEnabled">
    <n-form-item label="并发上限" :feedback="isDirty('subMaxParallel') ? '已修改未保存' : undefined">
      <n-space :wrap="false" align="center">
        <n-input-number
          :value="cfg.subMaxParallel"
          :min="SUB_MAX_PARALLEL_MIN"
          :max="SUB_MAX_PARALLEL_MAX"
          :disabled="!cfg.subAgentEnabled"
          size="small"
          class="font-mono"
          style="width: 176px"
          data-testid="agent-sub-parallel-input"
          data-agent-field="subMaxParallel"
          aria-label="子代理并发上限"
          @update:value="(v: number | null) => emit('num', 'subMaxParallel', v)"
        />
        <n-button
          size="tiny"
          quaternary
          circle
          aria-label="恢复并发上限默认"
          title="恢复并发上限默认"
          data-testid="agent-sub-reset-parallel"
          :disabled="!cfg.subAgentEnabled"
          @click="emit('reset', 'subParallel')"
        >
          <template #icon><RotateCcw :size="13" /></template>
        </n-button>
      </n-space>
    </n-form-item>
    <n-form-item label="子轮次上限" :feedback="isDirty('subMaxIterations') ? '已修改未保存' : undefined">
      <n-space :wrap="false" align="center">
        <n-input-number
          :value="cfg.subMaxIterations"
          :min="SUB_MAX_ITERATIONS_MIN"
          :max="SUB_MAX_ITERATIONS_MAX"
          :disabled="!cfg.subAgentEnabled"
          size="small"
          class="font-mono"
          style="width: 176px"
          data-testid="agent-sub-iterations-input"
          data-agent-field="subMaxIterations"
          aria-label="每个子代理最大轮次"
          @update:value="(v: number | null) => emit('num', 'subMaxIterations', v)"
        />
        <n-button
          size="tiny"
          quaternary
          circle
          aria-label="恢复子轮次上限默认"
          title="恢复子轮次上限默认"
          data-testid="agent-sub-reset-iterations"
          :disabled="!cfg.subAgentEnabled"
          @click="emit('reset', 'subIterations')"
        >
          <template #icon><RotateCcw :size="13" /></template>
        </n-button>
      </n-space>
    </n-form-item>
  </n-form>

  <n-divider title-placement="left" style="font-size: 12px; margin: 8px 0">权限</n-divider>

  <div :style="{ opacity: cfg.subAgentEnabled ? 1 : 0.55 }">
    <!-- 权限开关：统一 2 列 n-grid，每格都是「标签 84px + 开关 + 补充」三段式，开关纵向对齐。
      ask_user 与恢复默认也收进同一 grid，不再有 grid 外散行，避免有长有短。 -->
    <n-grid cols="2 s:1" x-gap="24" y-gap="12" responsive="screen">
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">exec 权限</span>
          <n-switch
            :value="cfg.subAllowExecCommand"
            :disabled="!cfg.subAgentEnabled"
            data-testid="agent-sub-perm-exec"
            aria-label="允许子代理执行命令"
            @update:value="(v: boolean) => emit('bool', 'subAllowExecCommand', v)"
          />
        </div>
      </n-gi>
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">文件写</span>
          <n-switch
            :value="cfg.subAllowFileWrite"
            :disabled="!cfg.subAgentEnabled"
            data-testid="agent-sub-perm-file"
            aria-label="允许子代理写文件"
            @update:value="(v: boolean) => emit('bool', 'subAllowFileWrite', v)"
          />
        </div>
      </n-gi>
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">skill 写</span>
          <n-switch
            :value="cfg.subAllowSkillWrite"
            :disabled="!cfg.subAgentEnabled"
            data-testid="agent-sub-perm-skill"
            aria-label="允许子代理写技能"
            @update:value="(v: boolean) => emit('bool', 'subAllowSkillWrite', v)"
          />
          <n-tooltip trigger="hover" placement="top">
            <template #trigger>
              <span class="text-xs text-secondary" style="cursor: help">高危</span>
            </template>
            开启后子代理可修改共享技能，请确认信任范围。
          </n-tooltip>
        </div>
      </n-gi>
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">memory 写</span>
          <n-switch
            :value="cfg.subAllowMemoryWrite"
            :disabled="!cfg.subAgentEnabled"
            data-testid="agent-sub-perm-memory"
            aria-label="允许子代理写记忆"
            @update:value="(v: boolean) => emit('bool', 'subAllowMemoryWrite', v)"
          />
          <n-tooltip trigger="hover" placement="top">
            <template #trigger>
              <span class="text-xs text-secondary" style="cursor: help">高危</span>
            </template>
            开启后子代理可修改共享记忆，请确认信任范围。
          </n-tooltip>
        </div>
      </n-gi>
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">ask_user</span>
          <n-switch :value="false" :disabled="true" data-testid="agent-sub-perm-ask" aria-label="子代理向用户提问（v1 锁定关闭）" />
          <AgentFieldHint text="v1 锁定：子代理不可向用户提问，后端强制为 false。" label="查看 ask_user 说明" />
        </div>
      </n-gi>
      <n-gi>
        <div style="display: flex; align-items: center; gap: 8px; min-height: 28px; min-width: 0">
          <span class="text-xs text-secondary agent-perm-label" style="flex: none; width: 84px">恢复默认</span>
          <n-button
            size="tiny"
            quaternary
            circle
            aria-label="恢复权限默认"
            title="恢复权限默认"
            data-testid="agent-sub-reset-perms"
            :disabled="!cfg.subAgentEnabled"
            @click="emit('reset', 'subPerms')"
          >
            <template #icon><RotateCcw :size="13" /></template>
          </n-button>
          <n-text v-if="isPermDirty" depth="3" style="font-size: 11px">已修改未保存</n-text>
        </div>
      </n-gi>
    </n-grid>

    <n-alert v-if="riskyPermissions" type="warning" :show-icon="true" class="mt-2" data-testid="agent-sub-risk-alert">
      已开启 skill 写或 memory 写：子代理可修改共享技能与记忆，请确认信任范围。
    </n-alert>
  </div>
</template>
<script setup lang="ts">
import { computed } from 'vue';
import { RotateCcw } from 'lucide-vue-next';
import AgentFieldHint from '../AgentFieldHint.vue';
import {
  SUB_MAX_ITERATIONS_MAX,
  SUB_MAX_ITERATIONS_MIN,
  SUB_MAX_PARALLEL_MAX,
  SUB_MAX_PARALLEL_MIN,
  type SubAgentConfig,
  type SubBoolField,
  type SubNumField,
  type SubResetField,
} from './subAgentFields';

const props = withDefaults(defineProps<{ cfg: SubAgentConfig; dirtyFields?: string[] }>(), { dirtyFields: () => [] });
const emit = defineEmits<{
  (e: 'bool', f: SubBoolField, v: boolean): void;
  (e: 'num', f: SubNumField, v: number | null): void;
  (e: 'reset', f: SubResetField): void;
}>();

const riskyPermissions = computed(() => props.cfg.subAllowSkillWrite || props.cfg.subAllowMemoryWrite);
const isPermDirty = computed(
  () =>
    props.dirtyFields.includes('subAllowExecCommand') ||
    props.dirtyFields.includes('subAllowFileWrite') ||
    props.dirtyFields.includes('subAllowSkillWrite') ||
    props.dirtyFields.includes('subAllowMemoryWrite')
);

function isDirty(field: string): boolean {
  return props.dirtyFields.includes(field);
}
</script>
