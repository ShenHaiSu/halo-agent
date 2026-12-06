import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useProviderTransferStore, TRANSFER_TEXT } from '@/stores/providerTransferStore';
import type { ImportManifest, ProvidersConfigDocument } from '@shared/bridge/hostBridge';

const manifest: ImportManifest = {
  schemaVersion: 1,
  exportedAtUtc: '2026-01-01T00:00:00Z',
  sourceMachine: 'MACHINE-A',
  usageRowCount: 2,
  manifestToken: 'token-1',
  providers: [
    {
      tempId: 't1',
      name: 'OpenAI 兼容',
      baseUrl: 'https://api.openai.com/v1',
      enabled: true,
      proxySummary: 'DIRECT (No Proxy)',
      requiresApiKey: true,
      models: [
        { id: 'gpt-4o', displayName: 'GPT-4o', relation: 'overlap', localEnabled: true, defaultAction: true },
        { id: 'o3-mini', displayName: 'o3-mini', relation: 'new', localEnabled: false, defaultAction: true },
        { id: 'gpt-5', displayName: 'GPT-5', relation: 'new', localEnabled: false, defaultAction: false },
      ],
    },
  ],
};

const savedDoc: ProvidersConfigDocument = {
  activeProviderId: 'local-1',
  activeModelId: 'gpt-4o',
  providers: [],
};

const calls: Array<{ method: string; args: unknown[] }> = [];

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({
      selectExportFileDialog: async () => {
        calls.push({ method: 'selectExportFileDialog', args: [] });
        return { ok: true, data: 'C:/exports/a.haloexport' };
      },
      decodeExportFile: async (filePath: string, password: string) => {
        calls.push({ method: 'decodeExportFile', args: [filePath, password] });
        if (password === 'bad') {
          return { ok: false, code: 'EXPORT_DECRYPT_FAILED', message: '口令错误或文件损坏' };
        }
        if (filePath === 'garbage') {
          return { ok: false, code: 'EXPORT_ENVELOPE_INVALID', message: '不是有效的导出文件' };
        }
        return { ok: true, data: JSON.parse(JSON.stringify(manifest)) as ImportManifest };
      },
      applyImport: async (request: unknown) => {
        calls.push({ method: 'applyImport', args: [request] });
        const parsed = JSON.parse(JSON.stringify(request)) as { manifestToken: string };
        if (parsed.manifestToken === 'expired') {
          return { ok: false, code: 'IMPORT_TOKEN_EXPIRED', message: '清单已过期，请重新解密' };
        }
        return { ok: true, data: JSON.parse(JSON.stringify(savedDoc)) as ProvidersConfigDocument };
      },
      exportProviders: async () => ({ ok: true, data: 'C:/exports/a.haloexport' }),
    }),
  };
});

describe('providerTransferStore', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    calls.length = 0;
  });

  it('四步状态机：选文件 → 解密 → 填 key/模型 → 应用', async () => {
    const store = useProviderTransferStore();
    expect(store.step).toBe(1);

    const picked = await store.chooseFile();
    expect(picked.ok).toBe(true);
    expect(store.filePath).toBe('C:/exports/a.haloexport');
    expect(store.step).toBe(2);

    store.setPassword('pwd');
    const decoded = await store.decode();
    expect(decoded.ok).toBe(true);
    expect(store.step).toBe(3);
    expect(store.providers).toHaveLength(1);
    // 默认勾选 defaultAction=true 的两个模型
    expect(store.importedByTempId.t1).toEqual(['gpt-4o', 'o3-mini']);

    store.setApiKey('t1', 'sk-new-key');
    store.toggleModel('t1', 'gpt-5', true);
    expect(store.importedByTempId.t1).toContain('gpt-5');

    const applied = await store.apply();
    expect(applied.ok).toBe(true);
    expect(store.step).toBe(4);
    expect(store.lastAppliedCount).toBe(1);

    const applyCall = calls.find((c) => c.method === 'applyImport');
    const payload = applyCall?.args[0] as {
      manifestToken: string;
      providers: Array<{ tempId: string; apiKey: string; importedModelIds: string[] }>;
    };
    expect(payload.manifestToken).toBe('token-1');
    expect(payload.providers[0].apiKey).toBe('sk-new-key');
    expect(payload.providers[0].importedModelIds).toEqual(['gpt-4o', 'o3-mini', 'gpt-5']);
  });

  it('口令错误映射为可读文案并停留在第 2 步', async () => {
    const store = useProviderTransferStore();
    await store.chooseFile();
    store.setPassword('bad');
    const res = await store.decode();
    expect(res.ok).toBe(false);
    expect(store.errorCode).toBe('EXPORT_DECRYPT_FAILED');
    expect(store.errorMessage).toBe(TRANSFER_TEXT.decryptFailed);
    expect(store.step).toBe(2);
  });

  it('非导出文件映射为 EXPORT_ENVELOPE_INVALID 文案', async () => {
    const store = useProviderTransferStore();
    store.setFilePath('garbage');
    const res = await store.decode();
    expect(res.ok).toBe(false);
    expect(store.errorCode).toBe('EXPORT_ENVELOPE_INVALID');
    expect(store.errorMessage).toBe(TRANSFER_TEXT.envelopeInvalid);
  });

  it('令牌过期回到第 2 步并提示重新解密', async () => {
    const store = useProviderTransferStore();
    await store.chooseFile();
    store.setPassword('pwd');
    await store.decode();
    store.goStep(2);
    // 模拟后端令牌失效
    store.manifest = { ...manifest, manifestToken: 'expired' };
    const res = await store.apply();
    expect(res.ok).toBe(false);
    expect(store.errorCode).toBe('IMPORT_TOKEN_EXPIRED');
    expect(store.errorMessage).toBe(TRANSFER_TEXT.tokenExpired);
    expect(store.step).toBe(2);
  });

  it('未选文件时解密直接失败且不抛异常', async () => {
    const store = useProviderTransferStore();
    const res = await store.decode();
    expect(res.ok).toBe(false);
    expect(store.errorMessage).toBe(TRANSFER_TEXT.emptyFile);
  });

  it('reset 清空全部状态', async () => {
    const store = useProviderTransferStore();
    await store.chooseFile();
    store.setPassword('pwd');
    await store.decode();
    store.reset();
    expect(store.step).toBe(1);
    expect(store.filePath).toBe('');
    expect(store.password).toBe('');
    expect(store.manifest).toBeNull();
    expect(store.errorCode).toBe('');
  });

  it('未勾选 overlap 模型计入 uncheckedOverlapCount（保留本地提示）', async () => {
    const store = useProviderTransferStore();
    await store.chooseFile();
    store.setPassword('pwd');
    await store.decode();
    // 默认全选 → 未勾选 overlap 为 0
    expect(store.uncheckedOverlapCount).toBe(0);
    // 取消勾选 overlap 的 gpt-4o
    store.toggleModel('t1', 'gpt-4o', false);
    expect(store.uncheckedOverlapCount).toBe(1);
  });

  it('应用成功后记录后端完成文案（缺省为空串，UI 回退默认文案）', async () => {
    const store = useProviderTransferStore();
    await store.chooseFile();
    store.setPassword('pwd');
    await store.decode();
    const res = await store.apply();
    expect(res.ok).toBe(true);
    expect(store.step).toBe(4);
    expect(store.lastAppliedMessage).toBe('');
  });
});
