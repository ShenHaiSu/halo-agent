/** MCP 服务器管理 DTO（前端单一来源；后端 → 前端只发掩码，绝不含明文/密文）。 */

export type McpTransport = 'stdio' | 'sse' | 'streamable-http';

export type McpServerStatus = 'disconnected' | 'connecting' | 'connected' | 'error';

export interface McpServerListItem {
  id: string;
  name: string;
  enabled: boolean;
  transport: McpTransport;
  status: McpServerStatus;
  toolCount: number;
  errorMessage?: string;
}

export interface McpCredentialView {
  key: string;
  masked: string;
  hasValue: boolean;
}

export interface McpToolView {
  externalName: string;
  remoteName: string;
  description: string;
}

export interface McpServerDetail extends McpServerListItem {
  command?: string;
  args: string[];
  url?: string;
  timeoutSeconds: number;
  requireConfirm: boolean;
  env: McpCredentialView[];
  headers: McpCredentialView[];
}

/** 生命周期操作结果（桥信封直接透传）。 */
export interface McpOpResult {
  ok: boolean;
  code?: string;
  message?: string;
}
