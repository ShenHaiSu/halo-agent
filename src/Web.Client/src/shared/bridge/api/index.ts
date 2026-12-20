/** need21-F02: 域 API 组装（transport → 完整 HostBridgeApi；旧 wrapNativeHostBridge 的新形态）。 */
import type { BridgeTransport } from '../transport/transport';
import type {
  BridgeResponse,
  CardPreviewDto,
  HostBridgeApi,
  SpaceBranchResult,
  SpaceConfigDto,
  SpaceInstanceDto,
  SpacePromptPreviewDto,
} from '../protocol/types';
import { createAgentApi } from './agent';
import { createConfigApi } from './config';
import { createMcpApi } from './mcp';
import { createModelCatalogApi } from './modelCatalog';
import { createPluginApi } from './plugin';
import { createSessionApi } from './session';
import { createSystemApi } from './system';
import { normalizeBridgePayload } from './normalize';

export { createAgentApi, startAgentTurn, type StartAgentTurnParams } from './agent';
export { createConfigApi } from './config';
export { createMcpApi } from './mcp';
export { createModelCatalogApi } from './modelCatalog';
export { createPluginApi } from './plugin';
export { createSessionApi } from './session';
export { createSystemApi } from './system';

/** 由传输层组装完整桥接 API（Cef 与 Mock 共用；归一/兼容内聚在各域内）。 */
export function createHostBridgeApi(t: BridgeTransport): HostBridgeApi {
  return {
    ...createSystemApi(t),
    ...createConfigApi(t),
    ...createModelCatalogApi(t),
    ...createAgentApi(t),
    ...createPluginApi(t),
    ...createMcpApi(t),
    ...createSessionApi(t),
    // 空间会话桥：签名冻结，按方法名直透传输层；旧宿主缺方法由 transport 抛 BRIDGE_NOT_CONNECTED。
    async createSpaceSession(request) {
      return normalizeBridgePayload<BridgeResponse<SpaceInstanceDto>>(await t.call('createSpaceSession', request ?? {}));
    },
    async listSpaceSessions() {
      return normalizeBridgePayload<BridgeResponse<SpaceInstanceDto[]>>(await t.call('listSpaceSessions'));
    },
    async getSpaceConfig(sessionId) {
      return normalizeBridgePayload<BridgeResponse<SpaceConfigDto>>(await t.call('getSpaceConfig', sessionId ?? ''));
    },
    async saveSpaceConfig(request) {
      return normalizeBridgePayload<BridgeResponse<SpaceConfigDto>>(await t.call('saveSpaceConfig', request ?? {}));
    },
    async previewSpacePrompt(request) {
      return normalizeBridgePayload<BridgeResponse<SpacePromptPreviewDto>>(await t.call('previewSpacePrompt', request ?? {}));
    },
    async branchSpaceSession(request) {
      return normalizeBridgePayload<BridgeResponse<SpaceBranchResult>>(await t.call('branchSpaceSession', request ?? {}));
    },
    async importRoleplayCard() {
      return normalizeBridgePayload<BridgeResponse<CardPreviewDto>>(await t.call('importRoleplayCard', {}));
    },
  };
}
