<template>
  <n-config-provider :theme="activeTheme" :theme-overrides="activeThemeOverrides" :locale="zhCN" :date-locale="dateZhCN">
    <n-dialog-provider>
      <n-notification-provider placement="bottom-right">
        <n-message-provider>
          <div class="w-screen h-screen overflow-hidden flex flex-col bg-app text-primary select-none">
            <!-- 1. 主体可拖拽分栏区 -->
            <main class="flex-1 min-h-0 overflow-hidden">
              <n-split direction="horizontal" :size="splitSize" :min="0.16" :max="0.35" @update:size="handleSplitChange">
                <template #1>
                  <!-- Pane 1: 左侧工作区与多会话导航 (Workspace & Session Sidebar) -->
                  <WorkspaceSessionSidebar />
                </template>

                <template #2>
                  <!-- Pane 2: 右侧主工作台 -->
                  <section class="h-full flex flex-col bg-app overflow-hidden">
                    <!-- 顶部工作台导航与上下文水位仪 -->
                    <WorkbenchTopBar @open-settings="openSettingsModal('providers')" />
                    <!-- need22-P3 G5：Mock 显式红色横幅（禁止静默 Mock）+ 重试按钮 -->
                    <div
                      v-if="bridgeMock"
                      data-testid="bridge-mock-banner"
                      class="shrink-0 px-3 py-1.5 bg-red-600 text-white text-xs font-medium flex items-center justify-between gap-2"
                    >
                      <span>桥接未连接（Mock数据）——当前为本地 Mock 数据，仅供开发预览</span>
                      <button data-testid="bridge-retry-btn" class="underline hover:no-underline shrink-0" @click="onBridgeRetry">
                        重试连接
                      </button>
                    </div>

                    <!-- Stage 06 Agent 工作台：消息时间轴 + 输入舱 -->
                    <WorkbenchView />
                  </section>
                </template>
              </n-split>
            </main>

            <!-- 3. 底部遥测与系统状态栏 (StatusBar: 高度 26px, 仿 VS Code 底部状态条) -->
            <footer
              class="h-[26px] shrink-0 px-3 bg-sidebar border-t border-subtle flex items-center justify-between text-[11px] text-secondary font-mono"
            >
              <div class="flex items-center gap-4 min-w-0">
                <span class="flex items-center gap-1.5 text-primary">
                  <Monitor class="w-3.5 h-3.5 text-accent" />
                  <span>OS: {{ systemStore.systemInfo?.osDescription || 'Windows Desktop' }}</span>
                </span>

                <span
                  class="flex items-center gap-1.5 truncate cursor-pointer hover:text-primary"
                  title="点击配置数据与日志存储目录"
                  @click="openSettingsModal('storage')"
                >
                  <HardDrive class="w-3.5 h-3.5 text-emerald-400" />
                  <span>存储: {{ systemStore.storageConfig?.dataRootPath || 'C:\\HaloAgentData' }}</span>
                </span>
              </div>

              <div class="flex items-center gap-4 shrink-0">
                <span
                  class="flex items-center gap-1 cursor-pointer hover:text-primary"
                  title="点击配置全局或服务商代理"
                  data-testid="statusbar-proxy-indicator"
                  @click="openSettingsModal('network')"
                >
                  <Network class="w-3.5 h-3.5 text-sky-400" />
                  <span>代理: {{ configStore.globalProxySummaryText }}</span>
                </span>
                <button
                  v-if="orphanBadgeVisible"
                  type="button"
                  class="flex items-center gap-1 shrink-0 cursor-pointer text-amber-400 hover:text-primary"
                  title="点击查看未登记的历史库"
                  data-testid="orphan-history-badge"
                  @click="openOrphanHistorySettings"
                >
                  <AlertTriangle class="w-3.5 h-3.5" />
                  <span>孤儿历史库 {{ health.alertCount }}</span>
                </button>
                <span class="flex items-center gap-1">
                  <Hash class="w-3.5 h-3.5 text-amber-400" />
                  <span>SessionHash: {{ activeSessionHash }}</span>
                </span>
              </div>
            </footer>

            <!-- 设置中心抽屉 -->
            <SettingsCenterDrawer v-model:show="showSettingsModal" :default-tab="settingsModalTab" />
          </div>
        </n-message-provider>
      </n-notification-provider>
    </n-dialog-provider>
  </n-config-provider>
</template>

<script setup lang="ts">
import { ref, computed, nextTick, onMounted, onUnmounted } from 'vue';
import { darkTheme, zhCN, dateZhCN } from 'naive-ui';
import { Monitor, HardDrive, Network, Hash, AlertTriangle } from 'lucide-vue-next';
import { buildHaloThemeOverrides } from '@shared/ui/appearance';
import { useAppearanceStore } from '@/stores/appearanceStore';
import { useSystemStore } from '@/stores/systemStore';
import { useConfigStore } from '@/stores/configStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useAgentConfigStore } from '@/stores/agentConfigStore';
import WorkspaceSessionSidebar from '@features/workspace/components/WorkspaceSessionSidebar.vue';
import WorkbenchTopBar from '@features/shell/components/WorkbenchTopBar.vue';
import WorkbenchView from '@/views/WorkbenchView.vue';
import SettingsCenterDrawer from '@features/settings/components/SettingsCenterDrawer.vue';
import { isBridgeMock } from '@shared/bridge/hostBridge';
import { negotiate } from '@shared/bridge/proxy';
import { ensureAgentWiring } from '@/stores/agentWiring';
import { useWorkspaceHealthStore } from '@/stores/workspaceHealthStore';

const health = useWorkspaceHealthStore();
const systemStore = useSystemStore();
const appearanceStore = useAppearanceStore();
const configStore = useConfigStore();
const workspaceStore = useWorkspaceStore();
// need21-F05：agent 跨 store 接线（旧 stores/agentStore.ts 转发的继承者；幂等，需 pinia 上下文内调用）。
ensureAgentWiring();

const showSettingsModal = ref(false);
const settingsModalTab = ref<'appearance' | 'providers' | 'network' | 'storage' | 'runtime'>('appearance');

const splitSize = ref(0.22);
const lastExpandedSplitSize = ref(0.22);

function openSettingsModal(tab: 'appearance' | 'providers' | 'network' | 'storage' | 'runtime') {
  settingsModalTab.value = tab;
  showSettingsModal.value = true;
}

function openOrphanHistorySettings(): void {
  openSettingsModal('storage');
  void nextTick(() => {
    const panel = document.querySelector('[data-testid="orphan-history-panel"]');
    if (panel && typeof panel.scrollIntoView === 'function') panel.scrollIntoView({ block: 'nearest' });
  });
}

const activeTheme = computed(() => (systemStore.themeMode === 'dark' ? darkTheme : null));
const activeThemeOverrides = computed(() => buildHaloThemeOverrides(appearanceStore.settings, appearanceStore.themeMode));

const activeSessionHash = computed(() => workspaceStore.activeSession?.sessionHash || '-');

function handleSplitChange(val: number) {
  splitSize.value = val;
  if (val >= 0.16) {
    lastExpandedSplitSize.value = val;
  }
}
// need22-P3 G5：Mock 横幅状态（isBridgeMock 由桥接 init 显式标记）
const bridgeMock = ref(false);
const orphanBadgeVisible = computed(
  () =>
    !bridgeMock.value &&
    health.scanState !== 'idle' &&
    health.scanState !== 'unsupported' &&
    health.scanState !== 'failed' &&
    health.alertCount > 0
);
function refreshBridgeMockFlag(): void {
  try {
    bridgeMock.value = isBridgeMock();
  } catch (e) {
    console.warn('[app] mock flag read failed:', e);
  }
}
async function onBridgeRetry(): Promise<void> {
  try {
    await negotiate();
  } catch (e) {
    console.warn('[app] bridge retry failed:', e);
  } finally {
    refreshBridgeMockFlag();
  }
}
/** 页面隐藏/关闭时立即落盘外观配置，避免 300ms debounce 窗口内关窗口丢配置。 */
function flushAppearance(): void {
  void appearanceStore.flush();
}
function onVisibilityHidden(): void {
  if (document.visibilityState === 'hidden') flushAppearance();
}

const MIN_VEIL_MS = 800; // 初始化过快时的最小展示时长，避免闪屏

/** 淡出并移除静态 veil；幂等，多次调用安全。 */
function finishBoot(): void {
  const veil = document.getElementById('boot-veil');
  if (!veil || veil.classList.contains('is-leaving')) return;
  veil.classList.add('is-leaving');
  window.setTimeout(() => veil.remove(), 320); // 与 CSS transition .32s 对齐
}

onMounted(async () => {
  const startedAt = performance.now();
  // 孤儿历史库轻量扫描独立 fire-and-forget：不进 Promise.all，不延迟撤 veil；失败静默
  try {
    void health.scan().catch(() => undefined);
  } catch {
    /* 扫描通道不可用：静默跳过 */
  }
  try {
    await appearanceStore.loadAndApply();
    systemStore.setupEventListeners();
    document.addEventListener('visibilitychange', onVisibilityHidden);
    window.addEventListener('pagehide', flushAppearance);
    // 启动即异步预取工具 preset（不阻塞首屏，失败静默回退 coding）
    try {
      useAgentConfigStore().watchStorageChange();
    } catch {
      /* ignore */
    }
    const presetPrefetch = useAgentConfigStore()
      .loadConfig()
      .catch((e: unknown) => console.warn('[app] preset prefetch failed:', e));
    await Promise.all([systemStore.refreshAll(), configStore.initialize(), workspaceStore.initialize(), presetPrefetch]);
    refreshBridgeMockFlag();
  } finally {
    // 无论成功或抛错都撤掉 veil，绝不永久遮挡主界面
    const rest = Math.max(0, MIN_VEIL_MS - (performance.now() - startedAt));
    window.setTimeout(finishBoot, rest);
  }
});

onUnmounted(() => {
  document.removeEventListener('visibilitychange', onVisibilityHidden);
  window.removeEventListener('pagehide', flushAppearance);
});
</script>
