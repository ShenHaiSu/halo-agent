<template>
  <n-modal
    :show="show"
    preset="card"
    title="安装插件"
    style="max-width: 640px"
    :bordered="false"
    data-testid="plugin-install-modal"
    @update:show="onUpdateShow"
  >
    <div v-if="!plan" class="py-6 text-center text-secondary" data-testid="plugin-install-empty">
      请选择一个插件包（zip），安装前会展示权限与依赖供你确认。
    </div>
    <template v-else>
      <n-descriptions :column="2" size="small" label-placement="left" class="mb-3">
        <n-descriptions-item label="名称">{{ plan.name }}</n-descriptions-item>
        <n-descriptions-item label="id">{{ plan.id }}</n-descriptions-item>
        <n-descriptions-item label="版本">{{ plan.version }}</n-descriptions-item>
        <n-descriptions-item label="类型">{{ plan.kind }}</n-descriptions-item>
      </n-descriptions>

      <div class="pi-section">
        <div class="pi-section-title text-secondary">能力</div>
        <n-tag v-for="c in plan.capabilityKinds" :key="c" size="small" round :bordered="false" class="pi-tag">
          {{ capabilityLabel(c) }}
        </n-tag>
        <span v-if="plan.capabilityKinds.length === 0" class="text-secondary text-xs">未声明能力</span>
      </div>

      <div class="pi-section">
        <div class="pi-section-title text-secondary">权限</div>
        <n-tag v-for="perm in plan.permissions" :key="perm" size="small" round :bordered="false" type="warning" class="pi-tag">
          {{ permissionLabel(perm) }}
        </n-tag>
        <span v-if="plan.permissions.length === 0" class="text-secondary text-xs">未声明权限</span>
      </div>

      <div v-if="plan.commands.length > 0" class="pi-section">
        <div class="pi-section-title text-secondary">将执行的命令</div>
        <div v-for="cmd in plan.commands" :key="cmd" class="pi-command font-mono text-xs">{{ cmd }}</div>
      </div>

      <n-alert v-if="plan.warnings.length > 0" type="warning" :show-icon="true" class="mt-2">
        <ul class="pi-warnings">
          <li v-for="w in plan.warnings" :key="w">{{ w }}</li>
        </ul>
      </n-alert>
    </template>

    <template #footer>
      <div class="pi-footer">
        <n-button size="small" @click="emit('close')">取消</n-button>
        <n-button
          size="small"
          type="primary"
          :disabled="!plan"
          :loading="installing"
          data-testid="plugin-install-confirm"
          @click="emit('confirm')"
        >
          确认安装
        </n-button>
      </div>
    </template>
  </n-modal>
</template>

<script setup lang="ts">
import { PLUGIN_PERMISSION_LABELS, type PluginInstallPlan } from '@shared/bridge/hostBridge';

defineProps<{ show: boolean; plan: PluginInstallPlan | null; installing: boolean }>();

const emit = defineEmits<{ close: []; confirm: [] }>();

/** 弹窗显隐由父组件控制；关闭请求统一冒泡，避免在子组件内维护第二份状态。 */
function onUpdateShow(): void {
  emit('close');
}

function capabilityLabel(c: string): string {
  const map: Record<string, string> = { tools: '工具', bridgeMethods: '桥方法', ui: '界面' };
  return map[c] ?? c;
}

function permissionLabel(p: string): string {
  return PLUGIN_PERMISSION_LABELS[p] ?? p;
}
</script>

<style scoped>
.pi-section {
  margin-bottom: 10px;
}
.pi-section-title {
  font-size: 12px;
  margin-bottom: 4px;
}
.pi-tag {
  font-size: 11px;
  margin-right: 4px;
}
.pi-command {
  padding: 2px 0;
  word-break: break-all;
}
.pi-warnings {
  margin: 0;
  padding-left: 16px;
}
.pi-footer {
  display: flex;
  justify-content: flex-end;
  gap: 6px;
}
.mt-2 {
  margin-top: 8px;
}
.mb-3 {
  margin-bottom: 12px;
}
</style>
