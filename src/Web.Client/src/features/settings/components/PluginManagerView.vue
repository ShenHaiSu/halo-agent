<template>
  <div class="space-y-4 min-w-0 max-w-full overflow-x-hidden" data-testid="plugin-manager-tab">
    <n-card title="插件" size="small">
      <n-alert type="info" :show-icon="true" class="mb-3">
        插件以目录形式安装，默认不生效；仅加载可信来源插件。启用后其工具默认隐藏，需点名调用。停用/卸载下一轮对话起生效。
      </n-alert>
      <div class="pm-filters">
        <div class="pm-field">
          <div class="pm-field-label text-secondary">状态</div>
          <n-select
            v-model:value="statusFilter"
            :options="statusOptions"
            size="small"
            style="width: 130px"
            data-testid="pm-status-select"
          />
        </div>
        <div class="pm-field">
          <div class="pm-field-label text-secondary">搜索</div>
          <n-input
            v-model:value="keyword"
            clearable
            size="small"
            placeholder="按名称 / id 搜索"
            style="width: 220px"
            data-testid="pm-search"
          />
        </div>
        <div class="pm-field">
          <div class="pm-field-label">&nbsp;</div>
          <n-button size="small" data-testid="pm-refresh" :loading="store.loading" @click="onReload"> 刷新 </n-button>
        </div>
        <div class="pm-field pm-summary text-secondary">共 {{ store.plugins.length }} 个 · 已启用 {{ store.enabledCount }} 个</div>
      </div>
    </n-card>

    <n-card title="插件列表" size="small">
      <div v-if="store.loading" class="flex justify-center py-6"><n-spin /></div>
      <n-alert v-else-if="store.error" type="error" :show-icon="true" data-testid="pm-error">
        {{ store.error }}
      </n-alert>
      <div v-else-if="filtered.length === 0" class="py-6 text-center text-secondary" data-testid="pm-empty">
        暂无插件。将插件目录放入数据根 plugins/ 后点击刷新。
      </div>
      <div v-else class="pm-list">
        <n-card v-for="p in filtered" :key="p.id" size="small" class="pm-item" :data-testid="`pm-item-${p.id}`">
          <template #header>
            <div class="pm-item-head">
              <Puzzle class="w-4 h-4 text-blue-400 pm-icon" />
              <span class="pm-name">{{ p.name }}</span>
              <n-tag size="small" type="info" round>{{ p.version }}</n-tag>
              <n-tag size="small" :type="statusTagType(p.status)" round :bordered="false" :data-testid="`pm-status-${p.id}`">
                {{ statusLabel(p.status) }}
              </n-tag>
              <n-tag v-for="c in p.capabilityKinds" :key="c" size="small" round :bordered="false" class="pm-cap-tag">
                {{ capabilityLabel(c) }}
              </n-tag>
            </div>
          </template>
          <template #header-extra>
            <div class="pm-actions">
              <n-switch
                :value="p.enabled"
                :disabled="p.status === 'error'"
                size="small"
                :data-testid="`pm-toggle-${p.id}`"
                @update:value="(v: boolean) => onToggle(p, v)"
              />
            </div>
          </template>
          <div class="pm-meta text-secondary">
            <span class="pm-id">id: {{ p.id }}</span>
            <span v-if="p.description" class="pm-desc">{{ p.description }}</span>
            <span v-if="p.errorMessage" class="pm-err">{{ p.errorMessage }}</span>
          </div>
          <div class="pm-perms">
            <n-tag v-for="perm in p.permissions" :key="perm" size="small" round :bordered="false" type="warning" class="pm-perm-tag">
              {{ permissionLabel(perm) }}
            </n-tag>
          </div>
          <template #footer>
            <div class="pm-footer-actions">
              <n-button size="small" quaternary :data-testid="`pm-detail-${p.id}`" @click="onDetail(p)"> 详情 </n-button>
              <n-button size="small" quaternary type="error" :data-testid="`pm-uninstall-${p.id}`" @click="confirmUninstall(p)">
                卸载
              </n-button>
            </div>
          </template>
        </n-card>
      </div>
    </n-card>

    <n-modal v-model:show="showDetail" preset="card" title="插件详情" style="max-width: 720px" :bordered="false">
      <div v-if="store.detailLoading" class="flex justify-center py-6"><n-spin /></div>
      <template v-else-if="store.detail">
        <n-descriptions :column="2" size="small" label-placement="left" class="mb-3">
          <n-descriptions-item label="名称">{{ store.detail.summary.name }}</n-descriptions-item>
          <n-descriptions-item label="id">{{ store.detail.summary.id }}</n-descriptions-item>
          <n-descriptions-item label="版本">{{ store.detail.summary.version }}</n-descriptions-item>
          <n-descriptions-item label="状态">{{ statusLabel(store.detail.summary.status) }}</n-descriptions-item>
          <n-descriptions-item label="类型">{{ store.detail.summary.kind }}</n-descriptions-item>
          <n-descriptions-item label="工具数">{{ store.detail.tools.length }}</n-descriptions-item>
        </n-descriptions>
        <n-collapse>
          <n-collapse-item title="工具" name="tools">
            <div v-if="store.detail.tools.length === 0" class="text-secondary text-xs">无工具声明</div>
            <div v-for="t in store.detail.tools" :key="t.externalName" class="pm-detail-row">
              <span class="font-mono text-xs">{{ t.externalName }}</span>
              <span class="text-secondary text-xs">{{ t.description }}（{{ t.exposure }}）</span>
            </div>
          </n-collapse-item>
          <n-collapse-item title="桥方法" name="methods">
            <div v-if="store.detail.bridgeMethods.length === 0" class="text-secondary text-xs">无桥方法声明</div>
            <div v-for="m in store.detail.bridgeMethods" :key="m.externalName" class="pm-detail-row">
              <span class="font-mono text-xs">{{ m.externalName }}</span>
            </div>
          </n-collapse-item>
          <n-collapse-item title="权限" name="perms">
            <div v-if="store.detail.summary.permissions.length === 0" class="text-secondary text-xs">无权限声明</div>
            <n-tag
              v-for="perm in store.detail.summary.permissions"
              :key="perm"
              size="small"
              round
              :bordered="false"
              type="warning"
              class="pm-perm-tag"
            >
              {{ permissionLabel(perm) }}
            </n-tag>
          </n-collapse-item>
          <n-collapse-item title="凭据" name="secrets">
            <div v-if="store.detail.secrets.length === 0" class="text-secondary text-xs">无凭据项</div>
            <div v-for="s in store.detail.secrets" :key="s.key" class="pm-detail-row">
              <span class="font-mono text-xs">{{ s.key }}</span>
              <span class="text-secondary text-xs">{{ s.masked }}（{{ s.hasValue ? '已配置' : '未配置' }}）</span>
            </div>
          </n-collapse-item>
        </n-collapse>
        <div v-if="panelComponent" class="pm-plugin-panel-wrap">
          <div class="pm-plugin-panel-title text-secondary">插件面板</div>
          <div :data-plugin-id="store.detail.summary.id" class="plugin-panel-slot" data-testid="pm-plugin-panel-slot">
            <component :is="panelComponent" />
          </div>
        </div>
      </template>
      <n-alert v-else type="warning" :show-icon="true">未找到插件详情</n-alert>
    </n-modal>
  </div>
</template>

<script setup lang="ts">
import { ref, computed, watch, defineAsyncComponent, type Component, onMounted, onUnmounted } from 'vue';
import { useMessage, useDialog } from 'naive-ui';
import { Puzzle } from 'lucide-vue-next';
import { usePluginStore } from '@/stores/pluginStore';
import { PLUGIN_STATUS_LABELS, PLUGIN_PERMISSION_LABELS, type PluginListItem, type PluginStatus } from '@shared/bridge/hostBridge';
import { findPanelEntry, resolvePluginPanelUrl } from '@shared/bridge/pluginPanel';

const store = usePluginStore();
const message = useMessage();
const dialog = useDialog();

const statusFilter = ref<'all' | PluginStatus>('all');
const keyword = ref('');
const showDetail = ref(false);

/** 懒加载的插件面板组件；详情关闭或插件停用时置空，实现卸载。 */
const panelComponent = ref<Component | null>(null);
const EmptyPanel = { template: '<div />' };

/**
 * 仅对已启用的沙箱插件渲染 plugin-panel 槽位：校验 entry、解析宿主资源 URL 后动态 import。
 * 运行时路径必须 @vite-ignore，避免 Vite 静态解析；加载失败降级空面板，不打断管理页。
 */
function syncPanelComponent(): void {
  const detail = store.detail;
  const summary = detail?.summary;
  if (!showDetail.value || !summary?.enabled || summary.kind !== 'sandboxed') {
    panelComponent.value = null;
    return;
  }
  const entry = findPanelEntry(detail?.ui ?? []);
  const url = entry ? resolvePluginPanelUrl(summary.id, entry) : null;
  if (!url) {
    panelComponent.value = null;
    return;
  }
  panelComponent.value = defineAsyncComponent({
    loader: () => import(/* @vite-ignore */ url).catch(() => EmptyPanel),
    timeout: 8000,
  });
}

watch([showDetail, () => store.detail], syncPanelComponent);

const statusOptions = [
  { label: '全部', value: 'all' },
  { label: '已启用', value: 'enabled' },
  { label: '已停用', value: 'disabled' },
  { label: '错误', value: 'error' },
];

const filtered = computed<PluginListItem[]>(() => {
  const q = keyword.value.trim().toLowerCase();
  return store.sorted.filter((p) => {
    if (statusFilter.value !== 'all' && p.status !== statusFilter.value) return false;
    if (!q) return true;
    return p.name.toLowerCase().includes(q) || p.id.toLowerCase().includes(q);
  });
});

function statusLabel(s: PluginStatus): string {
  return PLUGIN_STATUS_LABELS[s] ?? s;
}

function statusTagType(s: PluginStatus): 'success' | 'default' | 'error' | 'warning' | 'info' {
  if (s === 'enabled') return 'success';
  if (s === 'error') return 'error';
  if (s === 'disabled') return 'default';
  return 'info';
}

function capabilityLabel(c: string): string {
  const map: Record<string, string> = { tools: '工具', bridgeMethods: '桥方法', ui: '界面' };
  return map[c] ?? c;
}

function permissionLabel(p: string): string {
  return PLUGIN_PERMISSION_LABELS[p] ?? p;
}

function onReload(): void {
  void store.reload();
}

async function onToggle(p: PluginListItem, enabled: boolean): Promise<void> {
  const r = await store.toggleEnabled(p.id, enabled);
  if (r.ok) message.success(r.message || `已${enabled ? '启用' : '停用'} ${p.name}。下一轮对话起生效。`);
  else message.error(r.message || '开关失败');
}

async function onDetail(p: PluginListItem): Promise<void> {
  showDetail.value = true;
  await store.openDetail(p.id);
}

function confirmUninstall(p: PluginListItem): void {
  dialog.error({
    title: '确认卸载插件？',
    content: `将卸载 ${p.name}（${p.id}），目录保留一份 .deleted-时间.bak 备份后移除，不可撤销。下一轮对话起生效。`,
    positiveText: '确认卸载',
    negativeText: '取消',
    onPositiveClick: async () => {
      const r = await store.uninstall(p.id);
      if (r.ok) message.success(r.message || '已卸载');
      else message.error(r.message || '卸载失败');
    },
  });
}

onMounted(() => {
  store.attachBus();
  void store.reload();
});

onUnmounted(() => {
  store.detachBus();
});
</script>

<style scoped>
.pm-filters {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: flex-end;
}
.pm-field {
  display: flex;
  flex-direction: column;
  gap: 2px;
}
.pm-field-label {
  font-size: 12px;
}
.pm-summary {
  font-size: 12px;
  padding-bottom: 5px;
}
.pm-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.pm-item-head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.pm-icon {
  flex-shrink: 0;
}
.pm-name {
  font-weight: 600;
}
.pm-cap-tag,
.pm-perm-tag {
  font-size: 11px;
}
.pm-meta {
  display: flex;
  flex-direction: column;
  gap: 2px;
  font-size: 12px;
}
.pm-id {
  font-family: monospace;
}
.pm-err {
  color: #e88045;
}
.pm-perms {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  margin-top: 6px;
}
.pm-footer-actions {
  display: flex;
  gap: 6px;
}
.pm-detail-row {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  padding: 3px 0;
  border-bottom: 1px solid rgba(128, 128, 128, 0.15);
}
.mb-3 {
  margin-bottom: 12px;
}
.pm-plugin-panel-wrap {
  margin-top: 12px;
  border-top: 1px solid rgba(128, 128, 128, 0.15);
  padding-top: 10px;
}
.pm-plugin-panel-title {
  font-size: 12px;
  margin-bottom: 6px;
}
.plugin-panel-slot {
  min-height: 40px;
  max-width: 100%;
  overflow-x: hidden;
}
</style>
