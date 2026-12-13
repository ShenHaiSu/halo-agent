<template>
  <div class="space-y-4 min-w-0 max-w-full overflow-x-hidden" data-testid="mcp-tab">
    <n-card title="MCP 服务器" size="small">
      <n-alert type="info" :show-icon="true" class="mb-3">
        配置 stdio / SSE / Streamable HTTP 三类 MCP 服务器。凭据（环境变量 /
        请求头）仅在本机加密落盘，前端只见掩码；连接由宿主在后台维护，断开不影响主对话。
      </n-alert>
      <div class="flex items-center gap-2">
        <n-button size="small" type="primary" data-testid="mcp-add" @click="openCreate"> 新增服务器 </n-button>
        <n-button size="small" data-testid="mcp-refresh" :loading="store.loading" @click="onReload"> 刷新 </n-button>
      </div>
    </n-card>

    <n-card title="服务器列表" size="small">
      <div v-if="store.loading" class="flex justify-center py-6">
        <n-spin />
      </div>
      <n-alert v-else-if="store.lastError" type="error" :show-icon="true">
        {{ store.lastError }}
        <div class="mt-2">
          <n-button size="small" @click="onReload">重试</n-button>
        </div>
      </n-alert>
      <n-empty v-else-if="store.servers.length === 0" data-testid="mcp-empty" description="暂无 MCP 服务器，点「新增服务器」开始配置。" />
      <div v-else class="mcp-card-list" data-testid="mcp-list">
        <div v-for="item in store.servers" :key="item.id" class="mcp-card" data-testid="mcp-card">
          <div class="mcp-card-head">
            <div class="mcp-head-left">
              <span class="mcp-name">{{ item.name }}</span>
              <n-tag size="small" :bordered="false">{{ transportLabel(item.transport) }}</n-tag>
              <n-tag size="small" :type="statusTagType(item.status)" :bordered="false">
                {{ statusLabel(item.status) }}
              </n-tag>
            </div>
            <div class="mcp-head-right">
              <n-badge :value="item.toolCount" :max="999" size="small">
                <n-button size="tiny" @click="onViewTools(item)">工具</n-button>
              </n-badge>
              <n-switch size="small" :value="item.enabled" data-testid="mcp-toggle" @update:value="(v: boolean) => onToggle(item, v)" />
              <n-button size="tiny" @click="onRefresh(item)">刷新</n-button>
              <n-button size="tiny" @click="onEdit(item)">编辑</n-button>
              <n-button size="tiny" type="error" ghost @click="confirmDelete(item)">删除</n-button>
            </div>
          </div>
          <div v-if="item.errorMessage" class="mcp-card-err">{{ item.errorMessage }}</div>
        </div>
      </div>
    </n-card>

    <!-- 新增/编辑向导 -->
    <n-modal v-model:show="editorOpen" preset="card" :title="editingId ? '编辑服务器' : '新增服务器'" style="max-width: 640px">
      <div class="mcp-form">
        <div class="mcp-field">
          <label class="mcp-label">ID（小写字母/数字/连字符）</label>
          <n-input v-model:value="form.id" size="small" placeholder="如 github" :disabled="!!editingId" data-testid="mcp-form-id" />
        </div>
        <div class="mcp-field">
          <label class="mcp-label">名称</label>
          <n-input v-model:value="form.name" size="small" placeholder="展示名" data-testid="mcp-form-name" />
        </div>
        <div class="mcp-field">
          <label class="mcp-label">传输类型</label>
          <n-select v-model:value="form.transport" size="small" :options="transportOptions" data-testid="mcp-form-transport" />
        </div>
        <template v-if="form.transport === 'stdio'">
          <div class="mcp-field">
            <label class="mcp-label">命令</label>
            <n-input v-model:value="form.command" size="small" placeholder="如 npx" data-testid="mcp-form-command" />
          </div>
          <div class="mcp-field">
            <label class="mcp-label">参数（每行一个）</label>
            <n-input
              v-model:value="form.argsText"
              type="textarea"
              size="small"
              placeholder="-y&#10;@modelcontextprotocol/server-github"
              data-testid="mcp-form-args"
            />
          </div>
          <div class="mcp-field">
            <label class="mcp-label">环境变量凭据（KEY=VALUE 每行一个，VALUE 仅本次内存）</label>
            <n-input
              v-model:value="form.envText"
              type="textarea"
              size="small"
              placeholder="GITHUB_PERSONAL_ACCESS_TOKEN=ghp_xxx"
              data-testid="mcp-form-env"
            />
          </div>
        </template>
        <template v-else>
          <div class="mcp-field">
            <label class="mcp-label">URL</label>
            <n-input v-model:value="form.url" size="small" placeholder="https://example.com/sse" data-testid="mcp-form-url" />
          </div>
          <div class="mcp-field">
            <label class="mcp-label">请求头凭据（KEY=VALUE 每行一个，VALUE 支持 token 占位符）</label>
            <n-input
              v-model:value="form.headersText"
              type="textarea"
              size="small"
              :placeholder="headerPlaceholder"
              data-testid="mcp-form-headers"
            />
          </div>
        </template>
        <div class="mcp-field">
          <label class="mcp-label">超时（秒，1~300）</label>
          <n-input-number v-model:value="form.timeoutSeconds" size="small" :min="1" :max="300" data-testid="mcp-form-timeout" />
        </div>
        <div class="mcp-field-inline">
          <label class="mcp-label">启用</label>
          <n-switch v-model:value="form.enabled" size="small" data-testid="mcp-form-enabled" />
          <label class="mcp-label ml-4">风险关键词二次确认</label>
          <n-switch v-model:value="form.requireConfirm" size="small" data-testid="mcp-form-confirm" />
        </div>
      </div>
      <p v-if="formError" class="text-xs text-red-500 mt-2" data-testid="mcp-form-error">{{ formError }}</p>
      <template #footer>
        <div class="flex justify-end gap-2">
          <n-button size="small" @click="editorOpen = false">取消</n-button>
          <n-button size="small" type="primary" :loading="saving" data-testid="mcp-form-save" @click="onSave">保存</n-button>
        </div>
      </template>
    </n-modal>

    <!-- 工具列表 -->
    <n-modal v-model:show="toolsOpen" preset="card" title="已映射工具" style="max-width: 560px">
      <div v-if="store.tools.length === 0" class="text-sm text-secondary py-4">该服务器尚未连接或无工具，请先连接后刷新。</div>
      <div v-else class="mcp-tool-list">
        <div v-for="t in store.tools" :key="t.externalName" class="mcp-tool">
          <div class="mcp-tool-name">{{ t.externalName }}</div>
          <div class="mcp-tool-desc">{{ t.description || '（无描述）' }}</div>
        </div>
      </div>
      <template #footer>
        <div class="flex justify-end">
          <n-button size="small" @click="toolsOpen = false">关闭</n-button>
        </div>
      </template>
    </n-modal>
  </div>
</template>

<script setup lang="ts">
import { ref, reactive, onMounted, onUnmounted } from 'vue';
import { useMessage, useDialog } from 'naive-ui';
import { useMcpStore } from '@/stores/mcpStore';
import type { McpServerListItem, McpServerDetail, McpTransport, McpServerStatus } from '@shared/bridge/hostBridge';

const store = useMcpStore();
const message = useMessage();
const dialog = useDialog();

const transportOptions = [
  { label: 'stdio（本地进程）', value: 'stdio' },
  { label: 'SSE', value: 'sse' },
  { label: 'Streamable HTTP', value: 'streamable-http' },
];

const editorOpen = ref(false);
const toolsOpen = ref(false);
const saving = ref(false);
const editingId = ref<string | null>(null);
const formError = ref('');
const headerPlaceholder = 'Authorization=Bearer {{token}}';

const form = reactive({
  id: '',
  name: '',
  transport: 'stdio' as McpTransport,
  command: '',
  argsText: '',
  envText: '',
  url: '',
  headersText: '',
  timeoutSeconds: 30,
  enabled: true,
  requireConfirm: false,
});

function transportLabel(t: string): string {
  if (t === 'sse') return 'SSE';
  if (t === 'streamable-http') return 'HTTP';
  return 'stdio';
}

function statusLabel(s: McpServerStatus): string {
  switch (s) {
    case 'connected':
      return '已连接';
    case 'connecting':
      return '连接中';
    case 'error':
      return '错误';
    default:
      return '未连接';
  }
}

function statusTagType(s: McpServerStatus): 'success' | 'warning' | 'error' | 'default' {
  switch (s) {
    case 'connected':
      return 'success';
    case 'connecting':
      return 'warning';
    case 'error':
      return 'error';
    default:
      return 'default';
  }
}

function parsePairs(text: string): Record<string, string> {
  const out: Record<string, string> = {};
  for (const raw of (text || '').split('\n')) {
    const line = raw.trim();
    if (!line) continue;
    const eq = line.indexOf('=');
    if (eq <= 0) continue;
    const key = line.slice(0, eq).trim();
    const value = line.slice(eq + 1);
    if (key) out[key] = value;
  }
  return out;
}

function pairsToText(map: Array<{ key: string; masked: string; hasValue: boolean }>): string {
  // 编辑态只回显 KEY（值为空），明文凭据不回流前端。
  return map.map((c) => `${c.key}=`).join('\n');
}

function resetForm(): void {
  form.id = '';
  form.name = '';
  form.transport = 'stdio';
  form.command = '';
  form.argsText = '';
  form.envText = '';
  form.url = '';
  form.headersText = '';
  form.timeoutSeconds = 30;
  form.enabled = true;
  form.requireConfirm = false;
  formError.value = '';
}

function openCreate(): void {
  editingId.value = null;
  resetForm();
  editorOpen.value = true;
}

async function onEdit(item: McpServerListItem): Promise<void> {
  editingId.value = item.id;
  resetForm();
  await store.openDetail(item.id);
  const d = store.detail;
  if (d) fillForm(d);
  editorOpen.value = true;
}

function fillForm(d: McpServerDetail): void {
  form.id = d.id;
  form.name = d.name;
  form.transport = d.transport;
  form.command = d.command ?? '';
  form.argsText = (d.args ?? []).join('\n');
  form.envText = pairsToText(d.env ?? []);
  form.url = d.url ?? '';
  form.headersText = pairsToText(d.headers ?? []);
  form.timeoutSeconds = d.timeoutSeconds;
  form.enabled = d.enabled;
  form.requireConfirm = d.requireConfirm;
}

async function onSave(): Promise<void> {
  formError.value = '';
  const id = form.id.trim();
  if (!/^[a-z0-9][a-z0-9-]{1,47}$/.test(id)) {
    formError.value = 'ID 需匹配 [a-z0-9][a-z0-9-]{1,47}';
    return;
  }
  if (!form.name.trim()) {
    formError.value = '名称不能为空';
    return;
  }
  if (form.transport === 'stdio' && !form.command.trim()) {
    formError.value = 'stdio 传输需要命令';
    return;
  }
  if (form.transport !== 'stdio' && !/^https?:\/\//i.test(form.url.trim())) {
    formError.value = 'SSE/HTTP 传输需要 http(s) URL';
    return;
  }

  const envPairs = parsePairs(form.envText);
  const headerPairs = parsePairs(form.headersText);
  // 只有填写了明文值的项才进 secrets；留空表示保留原凭据（编辑态只回显 KEY）。
  const secrets: Record<string, string> = {};
  for (const [k, v] of Object.entries({ ...envPairs, ...headerPairs })) {
    if (v.length > 0) secrets[k] = v;
  }

  const detail: McpServerDetail = {
    id,
    name: form.name.trim(),
    transport: form.transport,
    status: 'disconnected',
    toolCount: 0,
    enabled: form.enabled,
    requireConfirm: form.requireConfirm,
    timeoutSeconds: Number(form.timeoutSeconds) || 30,
    args:
      form.transport === 'stdio'
        ? form.argsText
            .split('\n')
            .map((s) => s)
            .filter((s) => s.length > 0)
        : [],
    command: form.transport === 'stdio' ? form.command.trim() : undefined,
    url: form.transport === 'stdio' ? undefined : form.url.trim(),
    env: form.transport === 'stdio' ? Object.keys(envPairs).map((k) => ({ key: k, masked: '', hasValue: true })) : [],
    headers: form.transport === 'stdio' ? [] : Object.keys(headerPairs).map((k) => ({ key: k, masked: '', hasValue: true })),
  };

  saving.value = true;
  const r = await store.save(detail, secrets);
  saving.value = false;
  if (r.ok) {
    message.success(r.message || '已保存');
    editorOpen.value = false;
  } else {
    formError.value = r.message || '保存失败';
  }
}

async function onToggle(item: McpServerListItem, enabled: boolean): Promise<void> {
  const r = await store.toggleEnabled(item.id, enabled);
  if (r.ok) message.success(r.message || (enabled ? '已启用' : '已停用'));
  else message.error(r.message || '操作失败');
}

async function onRefresh(item: McpServerListItem): Promise<void> {
  const r = await store.refresh(item.id);
  if (r.ok) message.success(r.message || '已刷新');
  else message.error(r.message || '刷新失败');
}

async function onViewTools(item: McpServerListItem): Promise<void> {
  toolsOpen.value = true;
  await store.loadTools(item.id);
}

function confirmDelete(item: McpServerListItem): void {
  dialog.error({
    title: '确认删除？',
    content: `将删除 MCP 服务器 '${item.name}'，其已映射工具会一并卸载，不可撤销。`,
    positiveText: '确认删除',
    negativeText: '取消',
    onPositiveClick: async () => {
      const r = await store.remove(item.id);
      if (r.ok) message.success(r.message || '已删除');
      else message.error(r.message || '删除失败');
    },
  });
}

function onReload(): void {
  void store.reload();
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
.mcp-card-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}
.mcp-card {
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  padding: 8px 12px;
  min-width: 0;
}
.mcp-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex-wrap: wrap;
}
.mcp-head-left {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.mcp-head-right {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}
.mcp-name {
  font-weight: 600;
  min-width: 0;
  overflow-wrap: break-word;
}
.mcp-card-err {
  margin-top: 6px;
  font-size: 12px;
  color: #d03050;
  overflow-wrap: break-word;
}
.mcp-form {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.mcp-field {
  display: flex;
  flex-direction: column;
  gap: 4px;
}
.mcp-field-inline {
  display: flex;
  align-items: center;
  gap: 8px;
}
.mcp-label {
  font-size: 12px;
  color: var(--text-secondary, #888);
}
.mcp-tool-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-height: 50vh;
  overflow-y: auto;
}
.mcp-tool {
  border-bottom: 1px dashed var(--border-subtle);
  padding-bottom: 6px;
}
.mcp-tool-name {
  font-family: monospace;
  font-size: 12px;
}
.mcp-tool-desc {
  font-size: 12px;
  color: var(--text-secondary, #888);
  overflow-wrap: break-word;
}
</style>
