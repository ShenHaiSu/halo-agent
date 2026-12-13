/** MCP 域 API：薄封装 t.call + supports 降级 + normalizeBridgePayload camel 归一。 */
import type { BridgeTransport } from '../transport/transport';
import type { BridgeResponse, HostBridgeApi, McpServerListItem, McpServerDetail, McpToolView, McpOpResult } from '../protocol/types';
import { normalizeBridgePayload } from './normalize';

type McpMethods =
  | 'listMcpServers'
  | 'getMcpServerDetail'
  | 'upsertMcpServer'
  | 'removeMcpServer'
  | 'setMcpServerEnabled'
  | 'listMcpTools'
  | 'refreshMcpServer';

function unsupported<T>(code: string, message: string): BridgeResponse<T> {
  return { ok: false, code, message };
}

export function createMcpApi(t: BridgeTransport): Pick<HostBridgeApi, McpMethods> {
  return {
    async listMcpServers() {
      if (!t.supports('listMcpServers')) {
        return unsupported<McpServerListItem[]>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpServerListItem[]>>(await t.call('listMcpServers'));
      } catch (e) {
        return unsupported<McpServerListItem[]>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '列出 MCP 服务器失败');
      }
    },
    async getMcpServerDetail(id: string) {
      if (!t.supports('getMcpServerDetail')) {
        return unsupported<McpServerDetail>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpServerDetail>>(await t.call('getMcpServerDetail', id ?? ''));
      } catch (e) {
        return unsupported<McpServerDetail>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '获取 MCP 服务器详情失败');
      }
    },
    async upsertMcpServer(configJson: string) {
      if (!t.supports('upsertMcpServer')) {
        return unsupported<McpOpResult>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 配置');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpOpResult>>(await t.call('upsertMcpServer', configJson ?? '{}'));
      } catch (e) {
        return unsupported<McpOpResult>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '保存 MCP 服务器失败');
      }
    },
    async removeMcpServer(id: string) {
      if (!t.supports('removeMcpServer')) {
        return unsupported<McpOpResult>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpOpResult>>(await t.call('removeMcpServer', id ?? ''));
      } catch (e) {
        return unsupported<McpOpResult>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '删除 MCP 服务器失败');
      }
    },
    async setMcpServerEnabled(id: string, enabled: boolean) {
      if (!t.supports('setMcpServerEnabled')) {
        return unsupported<McpOpResult>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpOpResult>>(await t.call('setMcpServerEnabled', id ?? '', !!enabled));
      } catch (e) {
        return unsupported<McpOpResult>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '设置 MCP 服务器状态失败');
      }
    },
    async listMcpTools(id: string) {
      if (!t.supports('listMcpTools')) {
        return unsupported<McpToolView[]>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpToolView[]>>(await t.call('listMcpTools', id ?? ''));
      } catch (e) {
        return unsupported<McpToolView[]>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '列出 MCP 工具失败');
      }
    },
    async refreshMcpServer(id: string) {
      if (!t.supports('refreshMcpServer')) {
        return unsupported<McpOpResult>('MCP_UNSUPPORTED', '当前宿主不支持 MCP 功能');
      }
      try {
        return normalizeBridgePayload<BridgeResponse<McpOpResult>>(await t.call('refreshMcpServer', id ?? ''));
      } catch (e) {
        return unsupported<McpOpResult>('MCP_INVOKE_ERROR', (e as Error)?.message ?? '刷新 MCP 服务器失败');
      }
    },
  };
}
