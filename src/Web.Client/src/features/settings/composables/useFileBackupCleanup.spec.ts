import { describe, expect, it, vi, beforeEach } from 'vitest';
import { useFileBackupCleanup } from './useFileBackupCleanup';

const cleanupFileBackups = vi.fn();
const supportsHostBridgeMethod = vi.fn();

vi.mock('@shared/bridge/hostBridge', () => ({
  supportsHostBridgeMethod: (m: string) => supportsHostBridgeMethod(m),
}));

vi.mock('@/stores/systemStore', () => ({
  useSystemStore: () => ({ cleanupFileBackups }),
}));

describe('useFileBackupCleanup', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    supportsHostBridgeMethod.mockReturnValue(true);
  });

  it('sample 成功 → report.dryRun=true', async () => {
    cleanupFileBackups.mockResolvedValue({
      ok: true,
      data: {
        dryRun: true,
        scope: 'expired',
        retentionDays: 30,
        scannedFiles: 10,
        scannedBytes: 100,
        matchedFiles: 3,
        matchedBytes: 30,
        deletedFiles: 0,
        freedBytes: 0,
        failedEntries: 0,
        removedOrphanDirs: 0,
        removedEmptyDirs: 0,
        warnings: [],
      },
    });
    const { sample, report } = useFileBackupCleanup();
    const res = await sample(30, 'expired');
    expect(res.ok).toBe(true);
    expect(report.value?.dryRun).toBe(true);
  });

  it('purge 成功 → report.dryRun=false 且 deletedFiles>0', async () => {
    cleanupFileBackups.mockResolvedValue({
      ok: true,
      data: {
        dryRun: false,
        scope: 'expired',
        retentionDays: 30,
        scannedFiles: 10,
        scannedBytes: 100,
        matchedFiles: 3,
        matchedBytes: 30,
        deletedFiles: 3,
        freedBytes: 30,
        failedEntries: 0,
        removedOrphanDirs: 0,
        removedEmptyDirs: 0,
        warnings: [],
      },
    });
    const { purge, report } = useFileBackupCleanup();
    const res = await purge(30, 'expired');
    expect(res.ok).toBe(true);
    expect(report.value?.dryRun).toBe(false);
    expect(report.value!.deletedFiles).toBeGreaterThan(0);
  });

  it('canCleanup=false → 返回 STORAGE_UNSUPPORTED，不抛', async () => {
    supportsHostBridgeMethod.mockReturnValue(false);
    const { sample } = useFileBackupCleanup();
    const res = await sample(30, 'expired');
    expect(res.ok).toBe(false);
    expect(res.code).toBe('STORAGE_UNSUPPORTED');
    expect(cleanupFileBackups).not.toHaveBeenCalled();
  });

  it('忙态互斥：sampling 期间 purge 被拒', async () => {
    let resolve: (v: unknown) => void = () => {};
    cleanupFileBackups.mockReturnValue(
      new Promise((r) => {
        resolve = r;
      })
    );
    const { sample, purge } = useFileBackupCleanup();
    const p = sample(30, 'expired');
    // sampling 进行中
    const res = await purge(30, 'expired');
    expect(res.ok).toBe(false);
    expect(res.code).toBe('STORAGE_MAINTENANCE_BUSY');
    resolve({
      ok: true,
      data: {
        dryRun: true,
        scope: 'expired',
        retentionDays: 30,
        scannedFiles: 0,
        scannedBytes: 0,
        matchedFiles: 0,
        matchedBytes: 0,
        deletedFiles: 0,
        freedBytes: 0,
        failedEntries: 0,
        removedOrphanDirs: 0,
        removedEmptyDirs: 0,
        warnings: [],
      },
    });
    await p;
  });

  it('describeError 覆盖 INVALID_RETENTION_DAYS / INVALID_SCOPE / 默认分支', () => {
    const { describeError } = useFileBackupCleanup();
    expect(describeError('INVALID_RETENTION_DAYS', '兜底')).toBe('保留天数不合法');
    expect(describeError('INVALID_SCOPE', '兜底')).toBe('清理范围不合法');
    expect(describeError('UNKNOWN', '兜底')).toBe('兜底');
  });
});
