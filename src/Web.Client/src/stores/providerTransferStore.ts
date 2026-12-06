import { computed, ref } from 'vue';
import { defineStore } from 'pinia';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type {
  ApplyImportRequest,
  BridgeResponse,
  ImportManifest,
  ImportProviderManifest,
  ProvidersConfigDocument,
} from '@shared/bridge/hostBridge';

/** 向导文案集中常量，避免散落魔法字符串。 */
export const TRANSFER_TEXT = {
  decryptFailed: '口令错误或文件损坏',
  envelopeInvalid: '不是有效的导出文件',
  tokenExpired: '清单已过期，请重新解密',
  applyFailed: '导入失败，请稍后重试',
  emptyFile: '请先选择导出文件',
  emptyPassword: '请输入解密口令',
} as const;

export type TransferStep = 1 | 2 | 3 | 4;

/** 配置迁移向导状态机：选文件 → 输口令 → 逐 Provider 填 key → model 决策 → 应用导入。 */
export const useProviderTransferStore = defineStore('providerTransfer', () => {
  const step = ref<TransferStep>(1);
  const filePath = ref('');
  const password = ref('');
  const manifest = ref<ImportManifest | null>(null);
  const apiKeyByTempId = ref<Record<string, string>>({});
  const importedByTempId = ref<Record<string, string[]>>({});
  const loading = ref(false);
  const errorCode = ref('');
  const errorMessage = ref('');
  const lastAppliedCount = ref(0);
  const lastAppliedMessage = ref('');

  const providers = computed<ImportProviderManifest[]>(() => manifest.value?.providers ?? []);

  const canApply = computed(() => !!manifest.value && providers.value.length > 0 && !loading.value);

  // 未勾选的本地已有模型数：根治合入后这些模型将保留本地版本，仅作提示用。
  const uncheckedOverlapCount = computed(() =>
    providers.value.reduce((sum, p) => {
      const kept = importedByTempId.value[p.tempId] ?? [];
      return sum + p.models.filter((m) => m.relation === 'overlap' && !kept.includes(m.id)).length;
    }, 0)
  );

  function reset(): void {
    step.value = 1;
    filePath.value = '';
    password.value = '';
    manifest.value = null;
    apiKeyByTempId.value = {};
    importedByTempId.value = {};
    loading.value = false;
    errorCode.value = '';
    errorMessage.value = '';
    lastAppliedCount.value = 0;
    lastAppliedMessage.value = '';
  }

  function fail(code: string, message: string): void {
    errorCode.value = code;
    errorMessage.value = message;
  }

  function clearError(): void {
    errorCode.value = '';
    errorMessage.value = '';
  }

  /** 选择文件：走宿主原生对话框拿路径，前端不读文件内容。 */
  async function chooseFile(): Promise<BridgeResponse<string | null>> {
    clearError();
    loading.value = true;
    try {
      const res = await getHostBridge().selectExportFileDialog('');
      if (res.ok && res.data) {
        filePath.value = res.data;
        step.value = 2;
      }
      return res;
    } catch (err) {
      fail('FILE_DIALOG_ERROR', err instanceof Error ? err.message : String(err));
      return { ok: false, code: 'FILE_DIALOG_ERROR', message: errorMessage.value };
    } finally {
      loading.value = false;
    }
  }

  function setFilePath(path: string): void {
    filePath.value = path ?? '';
    clearError();
  }

  function setPassword(value: string): void {
    password.value = value ?? '';
    clearError();
  }

  /** 解密并生成清单；失败按错误码给出可读提示。 */
  async function decode(): Promise<BridgeResponse<ImportManifest>> {
    clearError();
    if (!filePath.value.trim()) {
      fail('IMPORT_EMPTY_FILE', TRANSFER_TEXT.emptyFile);
      return { ok: false, code: 'IMPORT_EMPTY_FILE', message: TRANSFER_TEXT.emptyFile };
    }

    loading.value = true;
    try {
      const res = await getHostBridge().decodeExportFile(filePath.value, password.value);
      if (res.ok && res.data) {
        manifest.value = res.data;
        apiKeyByTempId.value = {};
        importedByTempId.value = {};
        for (const p of res.data.providers) {
          apiKeyByTempId.value[p.tempId] = '';
          importedByTempId.value[p.tempId] = p.models.filter((m) => m.defaultAction).map((m) => m.id);
        }
        step.value = 3;
      } else {
        manifest.value = null;
        fail(res.code ?? 'EXPORT_DECRYPT_FAILED', resolveErrorMessage(res));
      }
      return res;
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      fail('EXPORT_DECRYPT_FAILED', message);
      return { ok: false, code: 'EXPORT_DECRYPT_FAILED', message };
    } finally {
      loading.value = false;
    }
  }

  function resolveErrorMessage(res: BridgeResponse<ImportManifest>): string {
    if (res.code === 'EXPORT_DECRYPT_FAILED') return TRANSFER_TEXT.decryptFailed;
    if (res.code === 'EXPORT_ENVELOPE_INVALID') return TRANSFER_TEXT.envelopeInvalid;
    return res.message || TRANSFER_TEXT.applyFailed;
  }

  function setApiKey(tempId: string, value: string): void {
    apiKeyByTempId.value = { ...apiKeyByTempId.value, [tempId]: value ?? '' };
    clearError();
  }

  function toggleModel(tempId: string, modelId: string, checked: boolean): void {
    const current = importedByTempId.value[tempId] ?? [];
    const next = checked ? Array.from(new Set([...current, modelId])) : current.filter((id) => id !== modelId);
    importedByTempId.value = { ...importedByTempId.value, [tempId]: next };
  }

  function setAllModels(tempId: string, checked: boolean): void {
    const provider = providers.value.find((p) => p.tempId === tempId);
    if (!provider) return;
    importedByTempId.value = {
      ...importedByTempId.value,
      [tempId]: checked ? provider.models.map((m) => m.id) : [],
    };
  }

  function goStep(next: TransferStep): void {
    step.value = next;
    clearError();
  }

  /** 应用导入；成功返回最新配置文档，失败写错误码不抛异常。 */
  async function apply(): Promise<BridgeResponse<ProvidersConfigDocument>> {
    clearError();
    if (!manifest.value) {
      fail('IMPORT_TOKEN_EXPIRED', TRANSFER_TEXT.tokenExpired);
      return { ok: false, code: 'IMPORT_TOKEN_EXPIRED', message: TRANSFER_TEXT.tokenExpired };
    }

    const request: ApplyImportRequest = {
      manifestToken: manifest.value.manifestToken,
      providers: providers.value.map((p) => ({
        tempId: p.tempId,
        apiKey: apiKeyByTempId.value[p.tempId] ?? '',
        importedModelIds: importedByTempId.value[p.tempId] ?? [],
      })),
    };

    loading.value = true;
    try {
      const res = await getHostBridge().applyImport(request);
      if (res.ok && res.data) {
        lastAppliedCount.value = request.providers.length;
        lastAppliedMessage.value = res.message ?? '';
        manifest.value = null;
        apiKeyByTempId.value = {};
        importedByTempId.value = {};
        step.value = 4;
      } else if (res.code === 'IMPORT_TOKEN_EXPIRED') {
        fail(res.code, TRANSFER_TEXT.tokenExpired);
        step.value = 2;
      } else {
        fail(res.code ?? 'IMPORT_APPLY_FAILED', res.message || TRANSFER_TEXT.applyFailed);
      }
      return res;
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      fail('IMPORT_APPLY_FAILED', message);
      return { ok: false, code: 'IMPORT_APPLY_FAILED', message };
    } finally {
      loading.value = false;
    }
  }

  return {
    step,
    filePath,
    password,
    manifest,
    apiKeyByTempId,
    importedByTempId,
    loading,
    errorCode,
    errorMessage,
    lastAppliedCount,
    lastAppliedMessage,
    providers,
    canApply,
    uncheckedOverlapCount,
    reset,
    chooseFile,
    setFilePath,
    setPassword,
    decode,
    setApiKey,
    toggleModel,
    setAllModels,
    goStep,
    apply,
  };
});
