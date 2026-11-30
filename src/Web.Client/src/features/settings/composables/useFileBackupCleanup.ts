import { computed, ref } from 'vue';
import type { FileBackupCleanupReport, FileBackupCleanupScope } from '@shared/bridge/hostBridge';
import { supportsHostBridgeMethod } from '@shared/bridge/hostBridge';
import { useSystemStore } from '@/stores/systemStore';
import { describeMaintenanceError } from './useStorageMaintenance';

export interface FileBackupCleanupCallResult {
  ok: boolean;
  code?: string;
  message?: string;
  data?: FileBackupCleanupReport | null;
}

/** 文件备份清理编排：能力探测、忙态互斥、统计/清理、错误文案。 */
export function useFileBackupCleanup() {
  const systemStore = useSystemStore();
  const sampling = ref(false);
  const cleaning = ref(false);
  const report = ref<FileBackupCleanupReport | null>(null);

  const canCleanup = computed(() => {
    try {
      return supportsHostBridgeMethod('cleanupFileBackups');
    } catch {
      return false;
    }
  });

  async function sample(retentionDays: number, scope: FileBackupCleanupScope): Promise<FileBackupCleanupCallResult> {
    return run(retentionDays, scope, true, sampling);
  }

  async function purge(retentionDays: number, scope: FileBackupCleanupScope): Promise<FileBackupCleanupCallResult> {
    return run(retentionDays, scope, false, cleaning);
  }

  async function run(
    retentionDays: number,
    scope: FileBackupCleanupScope,
    dryRun: boolean,
    busy: { value: boolean }
  ): Promise<FileBackupCleanupCallResult> {
    if (!canCleanup.value) {
      return {
        ok: false,
        code: 'STORAGE_UNSUPPORTED',
        message: describeError('STORAGE_UNSUPPORTED', '文件备份清理通道不可用'),
      };
    }
    if (sampling.value || cleaning.value) {
      return {
        ok: false,
        code: 'STORAGE_MAINTENANCE_BUSY',
        message: describeError('STORAGE_MAINTENANCE_BUSY', '清理进行中'),
      };
    }
    busy.value = true;
    try {
      const res = await systemStore.cleanupFileBackups({
        scope,
        retentionDays,
        dryRun,
      });
      if (!res.ok || !res.data) {
        const code = res.code || 'BACKUP_CLEANUP_FAILED';
        return {
          ok: false,
          code,
          message: res.message || describeError(code, '文件备份清理失败'),
        };
      }
      report.value = res.data;
      return { ok: true, message: res.message, data: res.data };
    } catch (e) {
      const code = 'BACKUP_CLEANUP_FAILED';
      return {
        ok: false,
        code,
        message: describeError(code, (e as Error)?.message || '文件备份清理失败'),
      };
    } finally {
      busy.value = false;
    }
  }

  function describeError(code: string | undefined, fallback: string): string {
    switch (code) {
      case 'INVALID_RETENTION_DAYS':
        return '保留天数不合法';
      case 'INVALID_SCOPE':
        return '清理范围不合法';
      default:
        return describeMaintenanceError(code, fallback);
    }
  }

  return { sampling, cleaning, report, canCleanup, sample, purge, describeError };
}
