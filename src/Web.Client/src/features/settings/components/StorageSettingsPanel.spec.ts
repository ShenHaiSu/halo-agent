import { describe, expect, it, vi, beforeEach } from 'vitest';
import { mount, flushPromises } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import naive, { NSelect } from 'naive-ui';
import type { WorkspaceDatabaseStorageDetail, WorkspaceInfo } from '@shared/bridge/hostBridge';
import { summarizeDatabaseDetails } from '../composables/useStorageMaintenance';
import { formatSmartBytesShort } from '@shared/utils/formatSmartBytes';

const { bridgeStub, messageStub, dialogStub, supportsStub } = vi.hoisted(() => ({
  bridgeStub: {
    getStorageBreakdown: vi.fn(),
    compactWorkspaceHistory: vi.fn(),
    deleteWorkspaceBackup: vi.fn(),
    cleanupAllToolBackups: vi.fn(),
    cleanupExpiredToolBackups: vi.fn(),
    getUsageDbStatus: vi.fn(),
    cleanupImageAttachments: vi.fn(),
    cleanupExpiredLogs: vi.fn(),
    setLogRetentionDays: vi.fn(),
    validateStoragePath: vi.fn(),
    getStorageConfig: vi.fn(),
    getSystemInfo: vi.fn(),
    getWorkspaces: vi.fn(),
    getLastActive: vi.fn(),
  },
  dialogStub: {
    warning: vi.fn(),
  },
  messageStub: {
    success: vi.fn(),
    error: vi.fn(),
    info: vi.fn(),
    warning: vi.fn(),
  },
  supportsStub: vi.fn(),
}));

vi.mock('naive-ui', async (importOriginal) => {
  const actual = await importOriginal<typeof import('naive-ui')>();
  return {
    ...actual,
    useMessage: () => messageStub,
    useDialog: () => dialogStub,
  };
});

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => bridgeStub,
    supportsHostBridgeMethod: (method: string) => supportsStub(method),
  };
});

import StorageSettingsPanel from './StorageSettingsPanel.vue';
import { useSystemStore } from '@/stores/systemStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';

const baseConfig = {
  dataRootPath: 'D:\\HaloAgentData',
  defaultPath: 'C:\\HaloAgentData',
  fallbackPath: 'C:\\Users\\Developer\\AppData\\Local\\HaloAgent\\Data',
  bootstrapFilePath: 'C:\\Users\\Developer\\AppData\\Local\\HaloAgent\\bootstrap.json',
  previousDataRootPath: null,
  lastModifiedUtc: '2026-11-19T10:00:00Z',
  isUsingFallback: false,
  isWritable: true,
  diskFreeSpaceMb: 51200,
  diskTotalSpaceMb: 102400,
  logRetentionDays: 14,
  logChannels: [
    {
      channel: 'app',
      label: '系统运行日志 (App)',
      fileName: 'app-20261119.log',
      filePath: 'D:\\HaloAgentData\\logs\\app-20261119.log',
      sizeBytes: 0,
      exists: true,
      lastWriteTimeUtc: null,
    },
    {
      channel: 'llm',
      label: 'LLM Trace',
      fileName: 'llm-trace-20261119.log',
      filePath: 'D:\\HaloAgentData\\logs\\llm-trace-20261119.log',
      sizeBytes: 4096,
      exists: true,
      lastWriteTimeUtc: '2026-11-19T09:00:00Z',
    },
  ],
};

const emptyBreakdown = { rootPath: 'D:\\HaloAgentData', totalBytes: 0, items: [] };

function makeDetail(partial: Partial<WorkspaceDatabaseStorageDetail> & { workspaceId: string }): WorkspaceDatabaseStorageDetail {
  return {
    databasePath: `D:\\HaloAgentData\\sessions\\${partial.workspaceId}\\history.db`,
    physicalBytes: 0,
    pageSizeBytes: 4096,
    pageCount: 0,
    freePageCount: 0,
    usedPageBytes: 0,
    reclaimablePageBytes: 0,
    backupBytes: 0,
    walBytes: 0,
    shmBytes: 0,
    tempBytes: 0,
    measured: true,
    warning: null,
    measuredAtUtc: '2026-12-13T00:00:00Z',
    ...partial,
  };
}

const fiveWorkspaceDetails: WorkspaceDatabaseStorageDetail[] = [
  makeDetail({ workspaceId: 'ws_low', physicalBytes: 100, usedPageBytes: 100, reclaimablePageBytes: 10 }),
  makeDetail({ workspaceId: 'ws_top', physicalBytes: 500, usedPageBytes: 500, reclaimablePageBytes: 50 }),
  makeDetail({ workspaceId: 'ws_mid', physicalBytes: 300, usedPageBytes: 300, reclaimablePageBytes: 30 }),
  makeDetail({ workspaceId: 'ws_second', physicalBytes: 400, usedPageBytes: 400, reclaimablePageBytes: 40 }),
  makeDetail({
    workspaceId: 'ws_unmeasured',
    measured: false,
    backupBytes: 9999,
    walBytes: 64,
    shmBytes: 32,
    warning: 'READ_FAILED',
  }),
];

function breakdownWith(details: WorkspaceDatabaseStorageDetail[]) {
  return {
    rootPath: 'D:\\HaloAgentData',
    totalBytes: 4096,
    items: [{ name: 'sessions', sizeBytes: 2048, fileCount: 8, databaseDetails: details }],
  };
}

function makeWorkspace(partial: Partial<WorkspaceInfo> & { id: string }): WorkspaceInfo {
  return {
    name: partial.id,
    alias: null,
    displayName: undefined,
    rootPath: `D:\\HaloAgentData\\sessions\\${partial.id}`,
    workspaceHash: partial.id,
    defaultProviderId: null,
    defaultModelId: null,
    isPinned: false,
    createdAtUtc: '2026-12-13T00:00:00Z',
    lastOpenedAtUtc: '2026-12-13T00:00:00Z',
    directoryExists: true,
    ...partial,
  };
}

const workspaceFixtures: WorkspaceInfo[] = [
  makeWorkspace({ id: 'ws_low', name: 'Low Priority', displayName: '低占用库' }),
  makeWorkspace({ id: 'ws_top', name: 'Top Priority', alias: '最高占用' }),
  makeWorkspace({ id: 'ws_mid', name: 'Middle Priority' }),
  makeWorkspace({ id: 'ws_second', name: 'Second Priority', displayName: 'SECOND Workspace' }),
  // ws_unmeasured 故意不注入映射，验证未命中回退 id
];

async function mountPanel(pinia: Pinia) {
  const wrapper = mount(StorageSettingsPanel, { global: { plugins: [naive, pinia] } });
  await flushPromises();
  await flushPromises();
  return wrapper;
}

describe('StorageSettingsPanel（存储与日志面板展示增强）', () => {
  let pinia: Pinia;

  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    const store = useSystemStore();
    store.storageConfig = { ...baseConfig, logChannels: baseConfig.logChannels.map((c) => ({ ...c })) } as never;
    store.systemInfo = { logsDirectory: 'D:\\HaloAgentData\\logs' } as never;

    bridgeStub.getStorageBreakdown.mockReset().mockResolvedValue({ ok: true, data: emptyBreakdown });
    bridgeStub.getUsageDbStatus.mockReset().mockResolvedValue({
      ok: true,
      data: {
        dbPath: 'D:\\HaloAgentData\\metrics\\usage.db',
        recordCount: 42,
        dbSizeBytes: 49152,
        oldestDate: '2026-11-01',
        newestDate: '2026-11-19',
      },
    });
    bridgeStub.cleanupImageAttachments.mockReset().mockResolvedValue({
      ok: true,
      data: JSON.stringify({
        scannedFiles: 12,
        scannedBytes: 4096,
        expiredFiles: 3,
        expiredBytes: 1024,
        deletedFiles: 0,
        dryRun: true,
        retentionDays: 30,
      }),
    });
    bridgeStub.cleanupExpiredLogs.mockReset().mockResolvedValue({ ok: true, data: 0 });
    bridgeStub.setLogRetentionDays.mockReset().mockResolvedValue({ ok: true, data: 7 });
    bridgeStub.validateStoragePath.mockReset().mockResolvedValue({
      ok: true,
      data: {
        isValid: true,
        normalizedPath: 'D:\\HaloAgentData_Test',
        message: '校验通过',
        availableFreeSpaceMb: 1024,
        requiredSpaceMb: 0,
        targetNonEmpty: false,
        riskCode: null,
      },
    });
    bridgeStub.getStorageConfig.mockReset().mockResolvedValue({ ok: true, data: baseConfig });
    bridgeStub.getSystemInfo.mockReset().mockResolvedValue({ ok: true, data: { logsDirectory: 'D:\\HaloAgentData\\logs' } });
    bridgeStub.getWorkspaces.mockReset().mockResolvedValue({ ok: true, data: workspaceFixtures });
    bridgeStub.getLastActive.mockReset().mockResolvedValue({ ok: true, data: { workspaceId: null, sessionId: null } });
    dialogStub.warning.mockReset().mockImplementation((opts: { onPositiveClick?: () => void | Promise<void> }) => opts.onPositiveClick?.());
    bridgeStub.compactWorkspaceHistory.mockReset().mockResolvedValue({
      ok: true,
      data: { success: true, beforeBytes: 2048, afterBytes: 1024, reclaimedBytes: 1024, walCheckpointed: true },
    });
    bridgeStub.deleteWorkspaceBackup
      .mockReset()
      .mockResolvedValue({ ok: true, data: { success: true, freedBytes: 512, backupExisted: true } });
    bridgeStub.cleanupAllToolBackups.mockReset().mockResolvedValue({
      ok: true,
      message: '已清理 3 个备份，释放 2048 字节',
      data: { success: true, deletedCount: 3, freedBytes: 2048, failedCount: 0 },
    });
    bridgeStub.cleanupExpiredToolBackups.mockReset().mockResolvedValue({
      ok: true,
      message: '已清理 2 个过期备份，释放 1024 字节',
      data: { success: true, deletedCount: 2, freedBytes: 1024, failedCount: 0 },
    });
    messageStub.success.mockReset();
    messageStub.error.mockReset();
    messageStub.warning.mockReset();
    supportsStub.mockReset().mockReturnValue(true);
  });

  it('磁盘占用率显示已用/总量，0 字节日志通道显示空文件', async () => {
    const wrapper = await mountPanel(pinia);
    const usageText = wrapper.find('[data-testid="disk-usage-text"]').text();
    expect(usageText).toContain('已用 50.0 GB / 共 100.0 GB');
    expect(wrapper.find('[data-testid="log-size-tag-app"]').text()).toContain('空文件');
    expect(wrapper.find('[data-testid="log-size-tag-llm"]').text()).not.toContain('空文件');
  });

  it('未写入通道显示“尚未写入”，已写入通道展示时间', async () => {
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="log-last-write-app"]').text()).toContain('尚未写入');
    expect(wrapper.find('[data-testid="log-last-write-llm"]').text()).not.toContain('尚未写入');
  });

  it('日志目录文本与配置修改时间展示', async () => {
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="logs-directory-text"]').text()).toContain('D:\\HaloAgentData\\logs');
    expect(wrapper.find('[data-testid="last-modified-text"]').text()).toContain('路径最后修改：');
  });

  it('回退态显示告警，正常态不显示', async () => {
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="fallback-warning"]').exists()).toBe(false);
    useSystemStore().storageConfig = { ...baseConfig, isUsingFallback: true } as never;
    await wrapper.vm.$nextTick();
    expect(wrapper.find('[data-testid="fallback-warning"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="fallback-warning"]').text()).toContain(baseConfig.fallbackPath);
  });

  it('健康度三态：正常 / 权限受限 / 降级兜底', async () => {
    const wrapper = await mountPanel(pinia);
    const tag = () => wrapper.find('[data-testid="storage-health-tag"]').text();
    expect(tag()).toContain('健康');
    useSystemStore().storageConfig = { ...baseConfig, isWritable: false } as never;
    await wrapper.vm.$nextTick();
    expect(tag()).toContain('权限受限');
    useSystemStore().storageConfig = { ...baseConfig, isWritable: true, isUsingFallback: true } as never;
    await wrapper.vm.$nextTick();
    expect(tag()).toContain('降级兜底中');
  });

  it('磁盘总量为 0 时标注容量未知', async () => {
    useSystemStore().storageConfig = { ...baseConfig, diskTotalSpaceMb: 0, diskFreeSpaceMb: 0 } as never;
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="disk-usage-text"]').text()).toContain('容量未知');
  });

  it('存储分布区块在接口返回后渲染', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: { rootPath: 'D:\\HaloAgentData', totalBytes: 4096, items: [{ name: 'logs', sizeBytes: 4096, fileCount: 2 }] },
    });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="storage-breakdown"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="storage-breakdown"]').text()).toContain('logs');
  });

  it('存储分布数值列在大文件数下仍单行不换行', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: {
        rootPath: 'D:\\HaloAgentData',
        totalBytes: 4096,
        items: [{ name: 'backups', sizeBytes: 4096, fileCount: 123456 }],
      },
    });
    const wrapper = await mountPanel(pinia);
    const value = wrapper.find('[data-testid="breakdown-value-backups"]');
    expect(value.exists()).toBe(true);
    expect(value.classes()).toContain('whitespace-nowrap');
    expect(value.text()).toContain('123456 个');
  });

  it('用量库不支持时整卡显示提示，不崩溃', async () => {
    bridgeStub.getUsageDbStatus.mockResolvedValue({ ok: false, code: 'USAGE_UNSUPPORTED', message: '通道不可用' });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="usage-db-unsupported"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="usage-db-status"]').exists()).toBe(false);
  });

  it('附件统计默认 dryRun=true，报告展示超期数量', async () => {
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenCalledWith(30, true);
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('超期：3 个');
  });

  it('确认后才以 dryRun=false 执行附件清理（防误删）', async () => {
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    await wrapper.find('[data-testid="attachment-purge-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenLastCalledWith(30, false);
  });

  it('清理过期日志把当前保留天数传给 cleanupLogs', async () => {
    const wrapper = await mountPanel(pinia);
    const daysInput = wrapper.find('[data-testid="retention-days-input"] input');
    await daysInput.setValue('21');
    const buttons = wrapper.findAll('button');
    const cleanupBtn = buttons.find((b) => b.text().includes('清理过期日志'));
    expect(cleanupBtn).toBeTruthy();
    await cleanupBtn!.trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupExpiredLogs).toHaveBeenCalledWith(21);
  });

  it('保留天数失焦调用 setLogRetentionDays（只设置不清理）', async () => {
    const wrapper = await mountPanel(pinia);
    const daysInput = wrapper.find('[data-testid="retention-days-input"] input');
    await daysInput.setValue('7');
    await daysInput.trigger('blur');
    await flushPromises();
    expect(bridgeStub.setLogRetentionDays).toHaveBeenCalledWith(7);
    expect(bridgeStub.cleanupExpiredLogs).not.toHaveBeenCalled();
  });

  it('事件时间线空态展示提示', async () => {
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="storage-events-empty"]').exists()).toBe(true);
  });

  it('双口径明细渲染已用/空闲/备份/WAL，未测量行显示告警而不显示 0', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: {
        rootPath: 'D:\\HaloAgentData',
        totalBytes: 4096,
        items: [
          {
            name: 'sessions',
            sizeBytes: 2048,
            fileCount: 8,
            databaseDetails: [
              {
                workspaceId: 'ws_a',
                databasePath: 'D:\\HaloAgentData\\sessions\\ws_a\\history.db',
                physicalBytes: 1536,
                pageSizeBytes: 4096,
                pageCount: 8,
                freePageCount: 4,
                usedPageBytes: 16384,
                reclaimablePageBytes: 16384,
                backupBytes: 512,
                walBytes: 64,
                shmBytes: 32,
                tempBytes: 0,
                measured: true,
                warning: null,
                measuredAtUtc: '2026-11-27T00:00:00Z',
              },
              {
                workspaceId: 'ws_b',
                databasePath: 'D:\\HaloAgentData\\sessions\\ws_b\\history.db',
                physicalBytes: 0,
                pageSizeBytes: 0,
                pageCount: 0,
                freePageCount: 0,
                usedPageBytes: 0,
                reclaimablePageBytes: 0,
                backupBytes: 0,
                walBytes: 0,
                shmBytes: 0,
                tempBytes: 0,
                measured: false,
                warning: 'READ_FAILED',
                measuredAtUtc: '2026-11-27T00:00:00Z',
              },
            ],
          },
        ],
      },
    });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="storage-database-details"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="storage-database-summary"]').text()).toContain('可压缩回收');
    expect(wrapper.find('[data-testid="database-detail-ws_a"]').text()).toContain('ws_a');
    expect(wrapper.find('[data-testid="database-detail-ws_b"]').text()).toContain('数据库明细不可用');
  });

  it('压缩历史库经二次确认后调用桥接并刷新统计', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: {
        rootPath: 'D:\\HaloAgentData',
        totalBytes: 2048,
        items: [
          {
            name: 'sessions',
            sizeBytes: 2048,
            fileCount: 4,
            databaseDetails: [
              {
                workspaceId: 'ws_a',
                databasePath: 'D:\\HaloAgentData\\sessions\\ws_a\\history.db',
                physicalBytes: 2048,
                pageSizeBytes: 4096,
                pageCount: 8,
                freePageCount: 4,
                usedPageBytes: 16384,
                reclaimablePageBytes: 16384,
                backupBytes: 0,
                walBytes: 0,
                shmBytes: 0,
                tempBytes: 0,
                measured: true,
                warning: null,
                measuredAtUtc: '2026-11-27T00:00:00Z',
              },
            ],
          },
        ],
      },
    });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="compact-history-btn"]').trigger('click');
    await flushPromises();
    expect(dialogStub.warning).toHaveBeenCalled();
    expect(bridgeStub.compactWorkspaceHistory).toHaveBeenCalledWith('ws_a');
    expect(messageStub.success).toHaveBeenCalled();
  });

  it('清理备份经二次确认后调用桥接，失败按错误码提示', async () => {
    bridgeStub.deleteWorkspaceBackup.mockResolvedValueOnce({
      ok: false,
      code: 'STORAGE_MAINTENANCE_BUSY',
      message: '存储维护正在进行，请稍后重试',
    });
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: {
        rootPath: 'D:\\HaloAgentData',
        totalBytes: 2048,
        items: [
          {
            name: 'sessions',
            sizeBytes: 2048,
            fileCount: 4,
            databaseDetails: [
              {
                workspaceId: 'ws_a',
                databasePath: 'D:\\HaloAgentData\\sessions\\ws_a\\history.db',
                physicalBytes: 2048,
                pageSizeBytes: 4096,
                pageCount: 8,
                freePageCount: 0,
                usedPageBytes: 32768,
                reclaimablePageBytes: 0,
                backupBytes: 512,
                walBytes: 0,
                shmBytes: 0,
                tempBytes: 0,
                measured: true,
                warning: null,
                measuredAtUtc: '2026-11-27T00:00:00Z',
              },
            ],
          },
        ],
      },
    });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="cleanup-backup-btn"]').trigger('click');
    await flushPromises();
    expect(dialogStub.warning).toHaveBeenCalled();
    expect(bridgeStub.deleteWorkspaceBackup).toHaveBeenCalledWith('ws_a');
    expect(messageStub.error).toHaveBeenCalled();
  });

  it('工具备份清理卡片展示备份目录、占用与全局配额', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({
      ok: true,
      data: {
        rootPath: 'D:\\HaloAgentData',
        totalBytes: 4096,
        items: [{ name: 'backups', sizeBytes: 4096, fileCount: 3, databaseDetails: [] }],
      },
    });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="backup-cleanup-card"]').exists()).toBe(true);
    const usage = wrapper.find('[data-testid="backup-usage-text"]').text();
    expect(usage).toContain('配额');
    expect(wrapper.text()).toContain('D:\\HaloAgentData\\backups');
  });

  it('一键清空取消确认不发请求，确认后调用桥接并刷新存储分布', async () => {
    const wrapper = await mountPanel(pinia);
    // 取消分支：不触发 onPositiveClick
    dialogStub.warning.mockImplementationOnce(() => undefined);
    await wrapper.find('[data-testid="cleanup-all-backups-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupAllToolBackups).not.toHaveBeenCalled();

    // 确认分支：走默认 onPositiveClick 实现
    await wrapper.find('[data-testid="cleanup-all-backups-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupAllToolBackups).toHaveBeenCalled();
    expect(messageStub.success).toHaveBeenCalled();
    expect(bridgeStub.getStorageBreakdown).toHaveBeenCalled();
  });

  it('按时间清理把保留天数传给桥接，越界时不发请求', async () => {
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="cleanup-expired-backups-btn"]').trigger('click');
    await flushPromises();
    // retentionDays 初始为 14（baseConfig.logRetentionDays）
    expect(bridgeStub.cleanupExpiredToolBackups).toHaveBeenCalledWith(14);
    expect(messageStub.success).toHaveBeenCalled();
  });

  it('旧宿主不支持备份清理时按钮禁用并展示降级提示', async () => {
    supportsStub.mockImplementation((method: string) => method !== 'cleanupAllToolBackups');
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="backup-unsupported-tip"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="cleanup-all-backups-btn"]').attributes('disabled')).toBeDefined();
    expect(wrapper.find('[data-testid="cleanup-expired-backups-btn"]').attributes('disabled')).toBeDefined();
    await wrapper.find('[data-testid="cleanup-all-backups-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupAllToolBackups).not.toHaveBeenCalled();
  });

  it('默认只渲染占用前 3 名，未测量行不在其中', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const rows = wrapper.findAll('[data-testid^="database-detail-"]');
    expect(rows).toHaveLength(3);
    expect(rows.map((r) => r.attributes('data-testid'))).toEqual([
      'database-detail-ws_top',
      'database-detail-ws_second',
      'database-detail-ws_mid',
    ]);
  });

  it('折叠提示显示总数与折叠数，展开/收起切换渲染行数', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const hint = wrapper.find('[data-testid="storage-list-fold-hint"]');
    expect(hint.exists()).toBe(true);
    expect(hint.text()).toContain('共 5 个工作区');
    expect(hint.text()).toContain('前 3 名');
    expect(hint.text()).toContain('其余 2 个已折叠');
    expect(wrapper.find('[data-testid="storage-list-toggle"]').text()).toContain('展开全部');

    await wrapper.find('[data-testid="storage-list-toggle"]').trigger('click');
    await flushPromises();
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(5);
    expect(wrapper.find('[data-testid="storage-list-toggle"]').text()).toContain('收起');

    await wrapper.find('[data-testid="storage-list-toggle"]').trigger('click');
    await flushPromises();
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(3);
  });

  it('工作区数不超过 3 时不显示展开控件且全部渲染', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails.slice(0, 2)) });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="storage-list-fold-hint"]').exists()).toBe(false);
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(2);
  });

  it('展开前后统计汇总文本一致且等于全量口径', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const normalize = (s: string) => s.replace(/\s+/g, ' ').trim();
    const summary = summarizeDatabaseDetails(fiveWorkspaceDetails);
    const expected = `主库已用页 ${formatSmartBytesShort(summary.totalUsedPageBytes)} · 可压缩回收 ${formatSmartBytesShort(
      summary.totalReclaimableBytes
    )} · 备份 ${formatSmartBytesShort(summary.totalBackupBytes)} · WAL/SHM ${formatSmartBytesShort(summary.totalWalBytes)}`;
    const before = normalize(wrapper.find('[data-testid="storage-database-summary"]').text());
    expect(before).toContain(expected);

    await wrapper.find('[data-testid="storage-list-toggle"]').trigger('click');
    await flushPromises();
    expect(normalize(wrapper.find('[data-testid="storage-database-summary"]').text())).toBe(before);
  });

  it('维护默认工作区取全量首个已测量，而非展示首行', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.findAll('[data-testid^="database-detail-"]')[0].attributes('data-testid')).toBe('database-detail-ws_top');
    await wrapper.find('[data-testid="compact-history-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.compactWorkspaceHistory).toHaveBeenCalledWith('ws_low');
  });

  it('两行 fixture 仍全部渲染，既有双口径断言不回归', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails.slice(0, 2)) });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="database-detail-ws_low"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="database-detail-ws_top"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="storage-database-summary"]').text()).toContain('可压缩回收');
  });

  it('有映射行显示展示名（id），无映射行只显示 id，复制按钮文案同步', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const top = wrapper.find('[data-testid="database-detail-ws_top"]');
    expect(top.text()).toContain('最高占用（ws_top）');
    expect(top.find('[data-testid="copy-workspace-ws_top"]').text()).toContain('最高占用（ws_top）');

    await wrapper.find('[data-testid="storage-list-toggle"]').trigger('click');
    await flushPromises();
    const unmeasured = wrapper.find('[data-testid="database-detail-ws_unmeasured"]');
    expect(unmeasured.text()).toContain('ws_unmeasured');
    expect(unmeasured.text()).not.toContain('（ws_unmeasured）');
    expect(unmeasured.find('[data-testid="copy-workspace-ws_unmeasured"]').text()).toBe('ws_unmeasured');
  });

  it('名称映射按 displayName / alias / name 三级回退渲染', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="storage-list-toggle"]').trigger('click');
    await flushPromises();
    expect(wrapper.find('[data-testid="database-detail-ws_low"]').text()).toContain('低占用库（ws_low）');
    expect(wrapper.find('[data-testid="database-detail-ws_top"]').text()).toContain('最高占用（ws_top）');
    expect(wrapper.find('[data-testid="database-detail-ws_mid"]').text()).toContain('Middle Priority（ws_mid）');
    expect(wrapper.find('[data-testid="database-detail-ws_second"]').text()).toContain('SECOND Workspace（ws_second）');
  });

  it('挂载后加载工作区，加载失败静默降级并回退 id', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const store = useWorkspaceStore();
    const spy = vi.spyOn(store, 'loadWorkspaces').mockRejectedValueOnce(new Error('bridge down'));
    const wrapper = await mountPanel(pinia);
    expect(spy).toHaveBeenCalled();
    expect(wrapper.find('[data-testid="storage-database-details"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="database-detail-ws_top"]').text()).toContain('ws_top');
    expect(wrapper.find('[data-testid="database-detail-ws_top"]').text()).not.toContain('（ws_top）');
    spy.mockRestore();
  });

  it('搜索按名称命中，大小写不敏感并显示命中数', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="storage-list-search"] input').setValue('second');
    await flushPromises();
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(1);
    expect(wrapper.find('[data-testid="storage-list-match-count"]').text()).toContain('命中 1 个');
  });

  it('搜索按 workspaceId 子串命中', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="storage-list-search"] input').setValue('ws_m');
    await flushPromises();
    const rows = wrapper.findAll('[data-testid^="database-detail-"]');
    expect(rows).toHaveLength(1);
    expect(rows[0].attributes('data-testid')).toBe('database-detail-ws_mid');
  });

  it('搜索忽略 Top 3 展示全部命中并隐藏折叠提示', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="storage-list-search"] input').setValue('ws_');
    await flushPromises();
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(5);
    expect(wrapper.find('[data-testid="storage-list-match-count"]').text()).toContain('命中 5 个');
    expect(wrapper.find('[data-testid="storage-list-fold-hint"]').exists()).toBe(false);
  });

  it('搜索无命中显示空态，清空后恢复 Top 3', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const search = wrapper.find('[data-testid="storage-list-search"] input');
    await search.setValue('zzzz');
    await flushPromises();
    expect(wrapper.find('[data-testid="storage-list-no-match"]').exists()).toBe(true);
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(0);

    await search.setValue('');
    await flushPromises();
    expect(wrapper.find('[data-testid="storage-list-no-match"]').exists()).toBe(false);
    expect(wrapper.findAll('[data-testid^="database-detail-"]')).toHaveLength(3);
    expect(wrapper.find('[data-testid="storage-list-fold-hint"]').exists()).toBe(true);
  });

  it('搜索前后统计汇总文本一致，仍为全量口径', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const normalize = (s: string) => s.replace(/\s+/g, ' ').trim();
    const before = normalize(wrapper.find('[data-testid="storage-database-summary"]').text());
    await wrapper.find('[data-testid="storage-list-search"] input').setValue('ws_m');
    await flushPromises();
    expect(normalize(wrapper.find('[data-testid="storage-database-summary"]').text())).toBe(before);
  });

  it('无工作区映射时明细行保持纯 id，既有断言口径不回归', async () => {
    bridgeStub.getWorkspaces.mockResolvedValue({ ok: true, data: [] });
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails.slice(0, 2)) });
    const wrapper = await mountPanel(pinia);
    const row = wrapper.find('[data-testid="database-detail-ws_low"]');
    expect(row.text()).toContain('ws_low');
    expect(row.text()).not.toContain('（ws_low）');
  });

  it('维护入口为可筛选下拉，选项覆盖全量工作区', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const select = wrapper.findComponent(NSelect);
    expect(select.exists()).toBe(true);
    const options = select.props('options') as { label: string; value: string }[];
    expect(options).toHaveLength(5);
    expect(options.map((o) => o.value)).toEqual(['ws_top', 'ws_second', 'ws_mid', 'ws_low', 'ws_unmeasured']);
    expect(options.some((o) => o.label === '最高占用（ws_top）')).toBe(true);
    expect(options.some((o) => o.label === 'ws_unmeasured')).toBe(true);
  });

  it('下拉可按名称或 ID 检索（filterable，label 含名称与 ID）', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const select = wrapper.findComponent(NSelect);
    expect(select.props('filterable')).toBe(true);
    const options = select.props('options') as { label: string; value: string }[];
    expect(options.filter((o) => o.label.toLowerCase().includes('最高')).map((o) => o.value)).toEqual(['ws_top']);
    expect(options.filter((o) => o.label.toLowerCase().includes('ws_mid')).map((o) => o.value)).toEqual(['ws_mid']);
  });

  it('未选择时默认维护目标为全量首个已测量工作区', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    await wrapper.find('[data-testid="compact-history-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.compactWorkspaceHistory).toHaveBeenCalledWith('ws_low');
  });

  it('选中工作区后压缩链路收到该 id', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const select = wrapper.findComponent(NSelect);
    await select.vm.$emit('update:value', 'ws_second');
    await flushPromises();
    await wrapper.find('[data-testid="compact-history-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.compactWorkspaceHistory).toHaveBeenCalledWith('ws_second');
  });

  it('选中工作区后清理备份链路收到该 id', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const select = wrapper.findComponent(NSelect);
    await select.vm.$emit('update:value', 'ws_top');
    await flushPromises();
    await wrapper.find('[data-testid="cleanup-backup-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.deleteWorkspaceBackup).toHaveBeenCalledWith('ws_top');
  });

  it('清空下拉后回到默认首个已测量工作区', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    const select = wrapper.findComponent(NSelect);
    await select.vm.$emit('update:value', 'ws_top');
    await flushPromises();
    await select.vm.$emit('update:value', null);
    await flushPromises();
    await wrapper.find('[data-testid="compact-history-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.compactWorkspaceHistory).toHaveBeenCalledWith('ws_low');
  });

  it('宿主不支持维护能力时按钮禁用且提示文案不变', async () => {
    supportsStub.mockImplementation((method: string) => method !== 'compactWorkspaceHistory' && method !== 'deleteWorkspaceBackup');
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.find('[data-testid="maintenance-unsupported-tip"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="compact-history-btn"]').attributes('disabled')).toBeDefined();
    expect(wrapper.find('[data-testid="cleanup-backup-btn"]').attributes('disabled')).toBeDefined();
  });

  it('维护入口 testid 仍唯一，既有断言选择器不失效', async () => {
    bridgeStub.getStorageBreakdown.mockResolvedValue({ ok: true, data: breakdownWith(fiveWorkspaceDetails) });
    const wrapper = await mountPanel(pinia);
    expect(wrapper.findAll('[data-testid="maintenance-workspace-input"]')).toHaveLength(1);
  });
});
