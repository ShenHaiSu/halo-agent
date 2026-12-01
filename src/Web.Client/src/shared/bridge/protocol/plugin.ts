/** 插件域 DTO（与后端 Host.Desktop.Plugins.*Dto 一一对应，camelCase 单一来源）。 */

export type PluginStatus = 'discovered' | 'validated' | 'disabled' | 'enabled' | 'error';
export type PluginKind = 'trusted' | 'sandboxed';

export interface PluginListItem {
  id: string;
  name: string;
  version: string;
  description?: string;
  status: PluginStatus;
  enabled: boolean;
  kind: PluginKind;
  capabilityKinds: string[];
  permissions: string[];
  toolCount: number;
  errorMessage?: string;
}

export interface PluginSecretView {
  key: string;
  masked: string;
  hasValue: boolean;
}

export interface PluginToolView {
  name: string;
  externalName: string;
  description: string;
  exposure: string;
  command?: string;
}

export interface PluginMethodView {
  method: string;
  externalName: string;
  command?: string;
}

export interface PluginUiView {
  slot: string;
  entry: string;
}

export interface PluginDetail {
  summary: PluginListItem;
  tools: PluginToolView[];
  bridgeMethods: PluginMethodView[];
  ui: PluginUiView[];
  secrets: PluginSecretView[];
}

export interface PluginOpResult {
  ok: boolean;
  code?: string;
  message?: string;
}

/** 安装前预检结论（后端 PluginInstallPlanDto 单一来源）。 */
export interface PluginInstallPlan {
  id: string;
  name: string;
  version: string;
  kind: PluginKind;
  permissions: string[];
  capabilityKinds: string[];
  commands: string[];
  warnings: string[];
  requiresConfirmation: boolean;
}

export const PLUGIN_STATUS_LABELS: Record<PluginStatus, string> = {
  discovered: '已发现',
  validated: '已校验',
  disabled: '已停用',
  enabled: '已启用',
  error: '错误',
};

export const PLUGIN_PERMISSION_LABELS: Record<string, string> = {
  'workspace.read': '读取工作区文件',
  'workspace.write': '写入工作区文件',
  'network.outbound': '发起网络请求',
  'secret.use': '使用已配置凭据',
  'ui.render': '渲染插件界面',
};
