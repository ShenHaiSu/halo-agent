import { describe, expect, it, vi, beforeEach } from 'vitest';
import { mount, flushPromises } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import naive from 'naive-ui';
import type { StorageBreakdown } from '@shared/bridge/hostBridge';

const { bridgeStub, messageStub, dialogStub } = vi.hoisted(() => ({
  bridgeStub: {
    cleanupImageAttachments: vi.fn(),
  },
  messageStub: {
    success: vi.fn(),
    error: vi.fn(),
  },
  dialogStub: {
    warning: vi.fn(),
  },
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
  };
});

import AttachmentCleanupCard from './AttachmentCleanupCard.vue';
import { useSystemStore } from '@/stores/systemStore';

const breakdown: StorageBreakdown = {
  rootPath: 'D:\\HaloAgentData',
  totalBytes: 4096,
  items: [
    { name: 'attachments', sizeBytes: 1024, fileCount: 2 },
    { name: 'sessions', sizeBytes: 3072, fileCount: 6, sessionAttachmentBytes: 2048, sessionAttachmentFileCount: 4 },
  ],
};

function reportJson(overrides: Record<string, unknown> = {}): string {
  return JSON.stringify({
    scannedFiles: 6,
    scannedBytes: 3072,
    expiredFiles: 3,
    expiredBytes: 1024,
    deletedFiles: 0,
    dryRun: true,
    retentionDays: 30,
    ...overrides,
  });
}

function mountCard(pinia: Pinia) {
  return mount(AttachmentCleanupCard, {
    props: { breakdown },
    global: { plugins: [naive, pinia] },
  });
}

describe('图片附件存储清理卡片', () => {
  let pinia: Pinia;

  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
    useSystemStore().storageConfig = { dataRootPath: 'D:\\HaloAgentData' } as never;
    bridgeStub.cleanupImageAttachments.mockReset().mockResolvedValue({ ok: true, data: reportJson() });
    messageStub.success.mockReset();
    messageStub.error.mockReset();
    dialogStub.warning.mockReset().mockImplementation((opts: { onPositiveClick?: () => void | Promise<void> }) => opts.onPositiveClick?.());
  });

  it('分别展示全局 blob 目录、全局占用与会话附件占用', () => {
    const wrapper = mountCard(pinia);
    expect(wrapper.find('[data-testid="attachment-cleanup-card"]').text()).toContain('D:\\HaloAgentData\\attachments');
    expect(wrapper.find('[data-testid="attachment-blob-usage-text"]').text()).toContain('2 个文件');
    expect(wrapper.find('[data-testid="attachment-session-usage-text"]').text()).toContain('4 个文件');
  });

  it('统计附件以仅全局 blob 的 dryRun 口径调用并渲染报告', async () => {
    const wrapper = mountCard(pinia);
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenCalledWith(30, true, null, false, true, false);
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('扫描：6 个');
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('超期：3 个');
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('未删除任何文件');
    expect(wrapper.emitted('refreshed')).toHaveLength(1);
  });

  it('无超期报告时禁用清理按钮，统计出超期后才启用', async () => {
    bridgeStub.cleanupImageAttachments
      .mockResolvedValueOnce({ ok: true, data: reportJson({ expiredFiles: 0 }) })
      .mockResolvedValueOnce({ ok: true, data: reportJson({ expiredFiles: 3 }) });
    const wrapper = mountCard(pinia);
    expect(wrapper.find('[data-testid="attachment-purge-btn"]').attributes('disabled')).toBeDefined();
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    expect(wrapper.find('[data-testid="attachment-purge-btn"]').attributes('disabled')).toBeDefined();
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    expect(wrapper.find('[data-testid="attachment-purge-btn"]').attributes('disabled')).toBeUndefined();
  });

  it('按天数清理经确认后只以全局 blob 作用域执行并展示删除数', async () => {
    const wrapper = mountCard(pinia);
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await flushPromises();
    const daysInput = wrapper.find('[data-testid="attachment-cleanup-card"] input');
    await daysInput.setValue('14');
    bridgeStub.cleanupImageAttachments.mockResolvedValueOnce({
      ok: true,
      data: reportJson({ expiredFiles: 3, deletedFiles: 3, dryRun: false, retentionDays: 14 }),
    });
    await wrapper.find('[data-testid="attachment-purge-btn"]').trigger('click');
    await flushPromises();
    expect(dialogStub.warning).toHaveBeenCalled();
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenLastCalledWith(14, false, null, false, true, false);
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('已删除 3 个文件');
    expect(wrapper.emitted('refreshed')).toHaveLength(2);
  });

  it('一键清空全局附件经确认后按 deleteAll 口径调用', async () => {
    bridgeStub.cleanupImageAttachments.mockResolvedValueOnce({
      ok: true,
      data: reportJson({ expiredFiles: 6, deletedFiles: 6, dryRun: false }),
    });
    const wrapper = mountCard(pinia);
    await wrapper.find('[data-testid="attachment-blob-purge-btn"]').trigger('click');
    await flushPromises();
    expect(dialogStub.warning).toHaveBeenCalled();
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenCalledWith(30, false, null, true, true, false);
    expect(wrapper.find('[data-testid="attachment-report"]').text()).toContain('已删除 6 个文件');
    expect(wrapper.emitted('refreshed')).toHaveLength(1);
  });

  it('破坏性动作忙态互斥，同一时刻只允许一个清理在途', async () => {
    let resolveFirst!: (value: { ok: boolean; data: string }) => void;
    bridgeStub.cleanupImageAttachments.mockImplementationOnce(() => new Promise((resolve) => (resolveFirst = resolve)));
    const wrapper = mountCard(pinia);
    await wrapper.find('[data-testid="attachment-stats-btn"]').trigger('click');
    await wrapper.find('[data-testid="attachment-blob-purge-btn"]').trigger('click');
    expect(bridgeStub.cleanupImageAttachments).toHaveBeenCalledTimes(1);
    resolveFirst({ ok: true, data: reportJson() });
    await flushPromises();
    expect(wrapper.emitted('refreshed')).toHaveLength(1);
  });
});
