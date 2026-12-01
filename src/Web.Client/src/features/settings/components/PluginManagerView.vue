<template>
  <div class="space-y-4 min-w-0 max-w-full overflow-x-hidden" data-testid="plugin-manager-tab">
    <n-card title="插件" size="small">
      <n-alert type="info" :show-icon="true" class="mb-3">
        插件以目录或 zip 包安装，默认停用；仅建议安装可信来源插件。启用后其工具默认隐藏，需点名调用。停用/卸载下一轮对话起生效。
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
          <div class="pm-field-label text-secondary">排序</div>
          <n-select v-model:value="sortKey" :options="sortOptions" size="small" style="width: 150px" data-testid="pm-sort-select" />
        </div>
        <div class="pm-field">
          <div class="pm-field-label text-secondary">搜索</div>
          <n-input
            v-model:value="keyword"
            clearable
            size="small"
            placeholder="按名称 / id 搜索"
            style="width: 200px"
            data-testid="pm-search"
          />
        </div>
        <div class="pm-field">
          <div class="pm-field-label">&nbsp;</div>
          <n-button size="small" data-testid="pm-refresh" :loading="store.loading" @click="onReload">刷新</n-button>
        </div>
        <div class="pm-field">
          <div class="pm-field-label">&nbsp;</div>
          <n-button size="small" type="primary" data-testid="pm-install" @click="onInstall">安装插件</n-button>
        </div>
        <div class="pm-field pm-summary text-secondary">共 {{ store.plugins.length }} 个 · 已启用 {{ store.enabledCount }} 个</div>
      </div>
    </n-card>

    <n-card title="插件列表" size="small">
      <div v-if="store.loading" class="flex justify-center py-6"><n-spin /></div>
      <n-alert v-else-if="store.error" type="error" :show-icon="true" data-testid="pm-error">{{ store.error }}</n-alert>
      <div v-else-if="filtered.length === 0" class="py-6 text-center text-secondary" data-testid="pm-empty">
        暂无插件。点击「安装插件」选择 zip 包，或把插件目录放进数据根的 plugins 目录后刷新。
      </div>
      <PluginListCard v-else :plugins="filtered" @toggle="onToggle" @detail="onDetail" @uninstall="confirmUninstall" @log="onShowLog" />
    </n-card>

    <PluginInstallDialog
      :show="showInstall"
      :plan="store.installPlan"
      :installing="store.installing"
      @close="closeInstall"
      @confirm="confirmInstall"
    />

    <n-modal v-model:show="showLog" preset="card" title="插件日志" style="max-width: 640px" :bordered="false">
      <div class="text-xs text-secondary mb-2">日志目录：{{ logPath }}</div>
      <pre class="pm-log-text">{{ logContent }}</pre>
      <template #footer>
        <div class="pm-footer-actions">
          <n-button size="small" @click="copyLog">复制路径</n-button>
          <n-button size="small" @click="showLog = false">关闭</n-button>
        </div>
      </template>
    </n-modal>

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
import { usePluginStore } from '@/stores/pluginStore';
import {
  getHostBridge,
  PLUGIN_STATUS_LABELS,
  PLUGIN_PERMISSION_LABELS,
  type PluginListItem,
  type PluginStatus,
} from '@shared/bridge/hostBridge';
import { findPanelEntry, resolvePluginPanelUrl } from '@shared/bridge/pluginPanel';
import PluginListCard from './PluginListCard.vue';
import PluginInstallDialog from './PluginInstallDialog.vue';

type SortKey = 'id' | 'name' | 'status' | 'tools';

const store = usePluginStore();
const message = useMessage();
const dialog = useDialog();

const statusFilter = ref<'all' | PluginStatus>('all');
const sortKey = ref<SortKey>('id');
const keyword = ref('');
const showDetail = ref(false);
const showInstall = ref(false);
const showLog = ref(false);
const logPath = ref('');
const logContent = ref('');

const panelComponent = ref<Component | null>(null);
const EmptyPanel = { template: '<div />' };

const statusOptions = [
  { label: '全部', value: 'all' },
  { label: '已启用', value: 'enabled' },
  { label: '已停用', value: 'disabled' },
  { label: '错误', value: 'error' },
];

const sortOptions = [
  { label: '按 id', value: 'id' as SortKey },
  { label: '按名称', value: 'name' as SortKey },
  { label: '按状态', value: 'status' as SortKey },
  { label: '按工具数', value: 'tools' as SortKey },
];

const filtered = computed<PluginListItem[]>(() => {
  const q = keyword.value.trim().toLowerCase();
  const list = store.plugins.filter((p) => {
    if (statusFilter.value !== 'all' && p.status !== statusFilter.value) return false;
    if (!q) return true;
    return p.name.toLowerCase().includes(q) || p.id.toLowerCase().includes(q);
  });
  const key = sortKey.value;
  return [...list].sort((a, b) => {
    if (key === 'name') return a.name.localeCompare(b.name);
    if (key === 'status') return a.status.localeCompare(b.status) || a.id.localeCompare(b.id);
    if (key === 'tools') return b.toolCount - a.toolCount || a.id.localeCompare(b.id);
    return a.id.localeCompare(b.id);
  });
});

function statusLabel(s: PluginStatus): string {
  return PLUGIN_STATUS_LABELS[s] ?? s;
}

function permissionLabel(p: string): string {
  return PLUGIN_PERMISSION_LABELS[p] ?? p;
}

/** 仅对已启用的沙箱插件懒加载 plugin-panel 槽位；停用或关闭详情即卸载。 */
function syncPanelComponent(): void {
  const summary = store.detail?.summary;
  if (!showDetail.value || !summary?.enabled || summary.kind !== 'sandboxed') {
    panelComponent.value = null;
    return;
  }
  const entry = findPanelEntry(store.detail?.ui ?? []);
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

function onReload(): void {
  void store.reload();
}

async function onToggle(p: PluginListItem, enabled: boolean): Promise<void> {
  const r = await store.toggleEnabled(p.id, enabled);
  if (r.ok) message.success(r.message || `已${enabled ? '启用' : '停用'} ${p.name}。`);
  else message.error(r.message || '开关失败');
}

async function onDetail(p: PluginListItem): Promise<void> {
  showDetail.value = true;
  await store.openDetail(p.id);
}

async function onInstall(): Promise<void> {
  const r = await store.pickInstallPackage();
  if (r.ok) showInstall.value = true;
  else if (r.message && r.message !== '已取消选择') message.warning(r.message);
}

async function confirmInstall(): Promise<void> {
  const r = await store.confirmInstall();
  if (r.ok) {
    showInstall.value = false;
    message.success(r.message || '已安装，启用后生效。');
  } else {
    message.error(r.message || '安装失败');
  }
}

function closeInstall(): void {
  showInstall.value = false;
  store.clearInstallPlan();
}

async function onShowLog(p: PluginListItem): Promise<void> {
  try {
    const res = await getHostBridge().getStorageConfig();
    logPath.value = res.ok && res.data ? `${res.data.dataRootPath}\\logs` : '(未获取到日志目录)';
    logContent.value = `插件：${p.id}\n状态：${statusLabel(p.status)}\n错误：${p.errorMessage ?? '(无)'}\n\n完整日志请打开目录：${logPath.value}`;
    showLog.value = true;
  } catch (err) {
    message.error(String(err));
  }
}

async function copyLog(): Promise<void> {
  try {
    await navigator.clipboard.writeText(logPath.value);
    message.success('已复制日志路径');
  } catch {
    message.warning('复制失败，请手动选择路径');
  }
}

function confirmUninstall(p: PluginListItem): void {
  dialog.error({
    title: '确认卸载插件？',
    content: `将卸载 ${p.name}（${p.id}），目录备份为 .deleted-时间.bak 后移除，不可撤销。下一轮对话起生效。`,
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
.pm-detail-row {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  padding: 3px 0;
  border-bottom: 1px solid rgba(128, 128, 128, 0.15);
}
.pm-perm-tag {
  font-size: 11px;
  margin-right: 4px;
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
.pm-log-text {
  max-height: 260px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
}
.pm-footer-actions {
  display: flex;
  justify-content: flex-end;
  gap: 6px;
}
.mb-3 {
  margin-bottom: 12px;
}
.mb-2 {
  margin-bottom: 8px;
}
</style>
