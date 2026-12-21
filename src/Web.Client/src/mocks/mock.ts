/** need22-P3 G5：Mock 桥接（四模块之 mock，仅开发用，显式标记，禁止静默）。
 * Mock 生效时 UI 必须展示红色横幅 MOCK_BANNER_TEXT + 重试按钮（见 App.vue 横幅）。 */
import { MOCK_BANNER_TEXT } from '@shared/bridge/protocol/types';

export { MOCK_BANNER_TEXT };

/** 是否处于 Mock 模式（proxy 在 negotiate/Bind 失败后显式设置，localStorage 可覆盖标记便于联调复现）。 */
const MOCK_FLAG_KEY = 'halo-bridge-mock';

export function isMockMode(): boolean {
  try {
    if (typeof sessionStorage !== 'undefined' && sessionStorage.getItem(MOCK_FLAG_KEY) === '1') return true;
  } catch (e) {
    console.warn('[bridge-mock] flag read failed:', e);
  }
  return (window as unknown as { __haloBridgeMock?: boolean }).__haloBridgeMock === true;
}

export function setMockMode(on: boolean): void {
  try {
    (window as unknown as { __haloBridgeMock?: boolean }).__haloBridgeMock = on;
    if (typeof sessionStorage !== 'undefined') {
      if (on) sessionStorage.setItem(MOCK_FLAG_KEY, '1');
      else sessionStorage.removeItem(MOCK_FLAG_KEY);
    }
  } catch (e) {
    console.warn('[bridge-mock] flag write failed:', e);
  }
}

/** Mock 横幅是否可见 = Mock 模式。调用方（App.vue）据此渲染红色横幅 + 重试按钮。 */
export function shouldShowMockBanner(): boolean {
  return isMockMode();
}

import type { HostBridgeApi } from '@shared/bridge/protocol/types';
import type {
  CardPreviewDto,
  PreviewSpacePromptRequest,
  SaveSpaceConfigRequest,
  SpaceConfigDto,
  SpaceInstanceDto,
  SpacePromptPreviewDto,
  SpaceSessionCreateRequest,
} from '@shared/bridge/protocol/hostApi';
import { createMockState } from './mockState';
import { mockModelCatalogMethods } from './mockModelCatalog';
import { mockProviderTransferMethods } from './mockProviderTransfer';
import { mockSystemMethods } from './mockSystem';
import { mockWorkspaceMethods } from './mockWorkspace';

/** need22-P5 J4：Mock 工厂（原 hostBridge.ts createBrowserMockBridge 整体搬迁；状态→MockState，方法→system/workspace 两组组合）。 */
export function createBrowserMockBridge(): HostBridgeApi {
  const s = createMockState();
  /** Mock 空间会话列表：新建后即时可见，供 ?mock 模式走查列表刷新与选中。 */
  const mockSpaceSessions: SpaceInstanceDto[] = [];
  const bridge = {
    ...mockSystemMethods(s),
    ...mockModelCatalogMethods(s),
    ...mockProviderTransferMethods(s),
    ...mockWorkspaceMethods(s),
    // 插件系统 Mock：空列表 + 无操作成功信封，显式空态（不静默伪造数据）。
    async listPlugins() {
      return { ok: true, data: [] };
    },
    async getPluginDetail() {
      return { ok: false, code: 'PLUGIN_NOT_FOUND', message: 'Mock 模式无插件详情' };
    },
    async setPluginEnabled() {
      return { ok: true, data: { ok: true } };
    },
    async uninstallPlugin() {
      return { ok: true, data: { ok: true } };
    },
    async listPluginMethods() {
      return { ok: true, data: [] };
    },
    async invokePluginMethod() {
      return { ok: false, code: 'PLUGIN_UNSUPPORTED', message: 'Mock 模式无插件方法' };
    },
    async selectPluginPackageDialog() {
      return { ok: true, data: 'C:\\HaloAgentData\\plugins\\demo-plugin.zip' };
    },
    async previewPluginInstall() {
      return { ok: false, code: 'PLUGIN_UNSUPPORTED', message: 'Mock 模式无插件安装' };
    },
    async installPlugin() {
      return { ok: false, code: 'PLUGIN_UNSUPPORTED', message: 'Mock 模式无插件安装' };
    },
    // MCP 服务器管理 Mock：空列表 + 显式空态（不静默伪造数据）。
    async listMcpServers() {
      return { ok: true, data: [] };
    },
    async getMcpServerDetail() {
      return { ok: false, code: 'MCP_SERVER_NOT_FOUND', message: 'Mock 模式无 MCP 服务器详情' };
    },
    async upsertMcpServer() {
      return { ok: false, code: 'MCP_UNSUPPORTED', message: 'Mock 模式无 MCP 配置' };
    },
    async removeMcpServer() {
      return { ok: false, code: 'MCP_UNSUPPORTED', message: 'Mock 模式无 MCP 配置' };
    },
    async setMcpServerEnabled() {
      return { ok: false, code: 'MCP_UNSUPPORTED', message: 'Mock 模式无 MCP 配置' };
    },
    async listMcpTools() {
      return { ok: true, data: [] };
    },
    async refreshMcpServer() {
      return { ok: false, code: 'MCP_UNSUPPORTED', message: 'Mock 模式无 MCP 配置' };
    },
    // 空间会话 Mock：显式 rp_* 会话与默认配置，禁止静默伪造业务数据。
    async createSpaceSession(request?: SpaceSessionCreateRequest) {
      const now = new Date().toISOString();
      const session: SpaceInstanceDto = {
        sessionId: `rp_mock_${Date.now().toString(36)}${Math.random().toString(36).substring(2, 6)}`,
        title: request?.title ?? '新角色扮演空间',
        setupComplete: false,
        cardLocked: false,
        activeCardId: request?.cardId ?? null,
        createdAtUtc: now,
        updatedAtUtc: now,
      };
      mockSpaceSessions.push(session);
      return { ok: true, data: session };
    },
    async listSpaceSessions() {
      return { ok: true, data: [...mockSpaceSessions] };
    },
    async getSpaceConfig(sessionId: string) {
      const config: SpaceConfigDto = {
        sessionId,
        setupComplete: false,
        cardLocked: false,
        activeCardId: null,
        cardMetadata: null,
        worldbookOrder: [],
        stateJson: '',
        providerId: null,
        modelId: null,
        updatedAtUtc: new Date().toISOString(),
      };
      return { ok: true, data: config };
    },
    async saveSpaceConfig(request: SaveSpaceConfigRequest) {
      const config: SpaceConfigDto = {
        sessionId: request.sessionId,
        setupComplete: request.setupComplete ?? false,
        cardLocked: false,
        activeCardId: request.activeCardId ?? null,
        cardMetadata: request.cardMetadata ?? null,
        worldbookOrder: request.worldbookOrder ?? [],
        stateJson: '',
        providerId: null,
        modelId: null,
        updatedAtUtc: new Date().toISOString(),
      };
      return { ok: true, data: config };
    },
    async previewSpacePrompt(_request: PreviewSpacePromptRequest) {
      const preview: SpacePromptPreviewDto = {
        prompt: '（Mock 提示词预览）',
        missing: ['activeCard', 'worldbook', 'events'],
        ready: false,
      };
      return { ok: true, data: preview };
    },
    async importRoleplayCard() {
      const preview: CardPreviewDto = {
        ok: true,
        name: 'Mock 角色卡',
        personalityFields: { description: '友善', personality: '温柔' },
      };
      return { ok: true, data: preview };
    },
  } as HostBridgeApi;
  s.self = bridge;
  return bridge;
}
