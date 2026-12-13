/** 配置迁移（导出/导入）Mock：假路径、内置清单（含 new/overlap）、应用后返回当前文档。 */
import type { ApplyImportRequest, HostBridgeApi, ImportManifest, ProvidersConfigDocument } from '@shared/bridge/protocol/types';
import type { MockState } from './mockState';

function buildMockManifest(): ImportManifest {
  return {
    schemaVersion: 1,
    exportedAtUtc: new Date().toISOString(),
    sourceMachine: 'MOCK-MACHINE-A',
    usageRowCount: 2,
    manifestToken: 'mock-manifest-token',
    providers: [
      {
        tempId: 'mock-provider-1',
        name: 'OpenAI 兼容（迁移）',
        baseUrl: 'https://api.openai.com/v1',
        enabled: true,
        proxySummary: 'DIRECT (No Proxy)',
        requiresApiKey: true,
        models: [
          { id: 'gpt-4o', displayName: 'GPT-4o', relation: 'overlap', localEnabled: true, defaultAction: true },
          { id: 'o3-mini', displayName: 'o3-mini', relation: 'new', localEnabled: false, defaultAction: true },
        ],
      },
      {
        tempId: 'mock-provider-2',
        name: 'DeepSeek 迁移',
        baseUrl: 'https://api.deepseek.com/v1',
        enabled: true,
        proxySummary: 'CUSTOM (http://127.0.0.1:7890)',
        requiresApiKey: true,
        models: [{ id: 'deepseek-chat', displayName: 'DeepSeek Chat', relation: 'new', localEnabled: false, defaultAction: true }],
      },
    ],
  };
}

export function mockProviderTransferMethods(s: MockState): Partial<HostBridgeApi> {
  return {
    async exportProviders(password: string) {
      await new Promise((resolve) => setTimeout(resolve, 200));
      const path = `C:\\HaloAgentData\\exports\\halo-providers-mock.haloexport`;
      return {
        ok: true,
        message: password ? '导出完成 (Mock)' : '导出完成（未设口令，仅混淆）(Mock)',
        data: path,
      };
    },
    async decodeExportFile(filePath: string, password: string) {
      await new Promise((resolve) => setTimeout(resolve, 200));
      if (!filePath) {
        return { ok: false, code: 'EXPORT_ENVELOPE_INVALID', message: '不是有效的导出文件' };
      }
      if (password === 'wrong-password') {
        return { ok: false, code: 'EXPORT_DECRYPT_FAILED', message: '口令错误或文件损坏' };
      }
      return { ok: true, message: '解密完成 (Mock)', data: buildMockManifest() };
    },
    async applyImport(request: ApplyImportRequest | string) {
      const parsed: ApplyImportRequest = typeof request === 'string' ? JSON.parse(request) : JSON.parse(JSON.stringify(request));
      if (parsed.manifestToken !== 'mock-manifest-token') {
        return { ok: false, code: 'IMPORT_TOKEN_EXPIRED', message: '清单已过期，请重新解密' };
      }

      const manifest = buildMockManifest();
      const doc: ProvidersConfigDocument = JSON.parse(JSON.stringify(s.mockProvidersDoc));
      for (const provider of manifest.providers) {
        const apply = parsed.providers.find((p) => p.tempId === provider.tempId);
        if (!apply) continue;
        const existing = doc.providers.find((p) => p.baseUrl.toLowerCase() === provider.baseUrl.toLowerCase());
        const importedModels = provider.models
          .filter((m) => apply.importedModelIds.includes(m.id))
          .map((m) => ({
            id: m.id,
            displayName: m.displayName,
            protocol: 'chat' as const,
            maxContextTokens: 128000,
            maxOutputTokens: 4096,
            temperature: 0.2,
            enabled: true,
            supportsVision: false,
            maxImagesPerTurn: 4,
            visionDetail: 'high',
            includeReasoningInHistory: true,
          }));
        // 勾选=用导出覆盖；未勾选的 overlap=保留本地原样；未勾选的 new=不引入。
        const keptLocal = existing
          ? existing.models.filter(
              (m) => !apply.importedModelIds.includes(m.id) && provider.models.some((pm) => pm.id === m.id && pm.relation === 'overlap')
            )
          : [];
        const models = [...importedModels, ...keptLocal];
        if (existing) {
          existing.name = provider.name;
          existing.enabled = provider.enabled;
          existing.models = models;
          if (apply.apiKey) {
            existing.apiKeyEncrypted = 'DPAPI_MOCK_CIPHER';
            existing.apiKeyMasked = `sk-****(len=${apply.apiKey.length})`;
            existing.hasApiKey = true;
            const slotId = `mock-slot-${provider.tempId}`;
            existing.apiKeySlots = [
              {
                id: slotId,
                alias: 'default',
                keyEncrypted: 'DPAPI_MOCK_CIPHER',
                keyMasked: `sk-****(len=${apply.apiKey.length})`,
                hasKey: true,
                createdAtUtc: new Date(0).toISOString(),
              },
            ];
            existing.activeKeyId = slotId;
          }
        } else {
          const slotId = `mock-slot-${provider.tempId}`;
          doc.providers.push({
            id: `mock-imported-${provider.tempId}`,
            name: provider.name,
            enabled: provider.enabled,
            baseUrl: provider.baseUrl,
            apiKeyEncrypted: apply.apiKey ? 'DPAPI_MOCK_CIPHER' : '',
            apiKeyMasked: apply.apiKey ? `sk-****(len=${apply.apiKey.length})` : '',
            hasApiKey: !!apply.apiKey,
            apiKeySlots: apply.apiKey
              ? [
                  {
                    id: slotId,
                    alias: 'default',
                    keyEncrypted: 'DPAPI_MOCK_CIPHER',
                    keyMasked: `sk-****(len=${apply.apiKey.length})`,
                    hasKey: true,
                    createdAtUtc: new Date(0).toISOString(),
                  },
                ]
              : [],
            activeKeyId: apply.apiKey ? slotId : null,
            proxyMode: 'None',
            customProxy: null,
            enableCustomHeaders: false,
            customHeaders: [],
            models,
          });
        }
      }
      s.mockProvidersDoc = doc;
      return { ok: true, message: '导入完成 (Mock)', data: JSON.parse(JSON.stringify(doc)) };
    },
    async selectExportFileDialog(initialPath?: string) {
      const input = window.prompt(
        '请输入模拟选择的导出文件路径：',
        initialPath || 'C:\\HaloAgentData\\exports\\halo-providers-mock.haloexport'
      );
      return { ok: true, data: input ? input.trim() : null };
    },
  };
}
