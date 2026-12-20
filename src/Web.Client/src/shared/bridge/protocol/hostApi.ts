/** need21-F02: HostBridgeApi 接口（旧 src/bridge/types.ts 尾部原样迁移，签名不变）。 */
import type {
  BackupCleanupResult,
  BridgeResponse,
  StorageBreakdown,
  StorageConfigInfo,
  StorageEventDto,
  StorageMigrationResult,
  StorageValidationResult,
  SystemRuntimeInfo,
  WorkspaceBackupCleanupResult,
  WorkspaceCompactionResult,
} from './base';
import type {
  ApplyImportRequest,
  GlobalNetworkSettings,
  ImportManifest,
  ProviderConfig,
  ProviderEndpointPreviewDto,
  ProvidersConfigDocument,
  ProxyConnectivityTestResult,
  SystemProxySnapshot,
} from './providers';
import type { FetchProviderModelsResult, ImportDiscoveredModelsRequest } from './modelCatalog';
import type { UnifiedLlmRequestDto } from './llm';
import type { PluginDetail, PluginInstallPlan, PluginListItem, PluginMethodView, PluginOpResult } from './plugin';
import type { McpServerListItem, McpServerDetail, McpToolView, McpOpResult } from './mcp';
import type {
  AgentConfigDocument,
  AppearanceSettingsDto,
  CompactionResultDto,
  ContextBudgetStatusDto,
  SessionDeletionResultDto,
  WorkspaceRemovalResultDto,
  FirstRoundTexts,
  HistoryCapabilities,
  HistoryDeleteResultDto,
  HistoryHealResultDto,
  HistoryTruncateResultDto,
  HistoryTurnDeleteResultDto,
  PromptConfigDocument,
  PromptDiagnosticsDto,
  PromptPreviewDto,
  SessionGoalDto,
  SessionMetadata,
  SkillMemoryDetail,
  SkillMemoryKind,
  SkillMemoryListItem,
  SkillMemoryOpResult,
  SkillMemoryScope,
  SkillMemoryScopeFilter,
  SubRuntimeInfo,
  SubSessionDetailDto,
  UiActiveState,
  UnifiedChatMessage,
  TurnSummary,
  TimelineBlockContentsResponse,
  TimelineToolResult,
  UsageDbStatus,
  UsageFilter,
  UsageFilterOptions,
  UsageOverview,
  UsagePage,
  UsageProviderShareItem,
  UsageTrend,
  WorkspaceInfo,
} from './domain';

/** 空间会话桥 DTO（与后端 SpaceSessionContracts 对齐，camelCase；实现属后续阶段）。 */
export interface SpaceInstanceDto {
  sessionId: string;
  title: string;
  setupComplete: boolean;
  cardLocked: boolean;
  activeCardId?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface SpaceSessionCreateRequest {
  title?: string | null;
  cardId?: string | null;
  cardJson?: string | null;
}

export interface RoleplayCardMetadataDto {
  displayName?: string | null;
  avatarRef?: string | null;
  tags: string[];
  note?: string | null;
}

export interface SpaceConfigDto {
  sessionId: string;
  setupComplete: boolean;
  cardLocked: boolean;
  activeCardId?: string | null;
  cardMetadata?: RoleplayCardMetadataDto | null;
  worldbookOrder: string[];
  stateJson: string;
  providerId?: string | null;
  modelId?: string | null;
  updatedAtUtc: string;
}

export interface SaveSpaceConfigRequest {
  sessionId: string;
  activeCardId?: string | null;
  cardMetadata?: RoleplayCardMetadataDto | null;
  worldbookOrder?: string[] | null;
  setupComplete?: boolean | null;
}

export interface PreviewSpacePromptRequest {
  sessionId: string;
  cardJson?: string | null;
  worldbookOrder?: string[] | null;
}

export interface SpacePromptPreviewDto {
  prompt: string;
  missing: string[];
  ready: boolean;
}

export interface BranchSpaceSessionRequest {
  sessionId: string;
  anchorMessageId: string;
  title?: string | null;
}

export interface SpaceBranchResult {
  sessionId: string;
  sourceSessionId: string;
  anchorSnapshotId?: string | null;
  anchorTurnId?: string | null;
  snapshotCount: number;
  cardDisplayName?: string | null;
  worldbookCount: number;
  eventCount: number;
  frozenAtUtc: string;
}

export interface HostBridgeApi {
  // Stage 01
  getSystemInfo: () => Promise<BridgeResponse<SystemRuntimeInfo>>;
  getStorageConfig: () => Promise<BridgeResponse<StorageConfigInfo>>;
  validateStoragePath: (targetPath: string) => Promise<BridgeResponse<StorageValidationResult>>;
  selectFolderDialog: (initialPath?: string) => Promise<BridgeResponse<string | null>>;
  changeStoragePath: (newPath: string, migrateData: boolean) => Promise<BridgeResponse<StorageMigrationResult>>;
  resetStoragePathToDefault: (migrateData: boolean) => Promise<BridgeResponse<StorageMigrationResult>>;
  openPathInExplorer: (targetPath: string) => Promise<BridgeResponse<boolean>>;
  /** 聊天 markdown 链接统一出口：后端转系统浏览器 / explorer，永不在 CEF 内渲染。 */
  openExternalLink: (href: string, workspaceRoot?: string) => Promise<BridgeResponse<boolean>>;
  cleanupExpiredLogs: (retentionDays?: number) => Promise<BridgeResponse<number>>;
  setLogRetentionDays: (retentionDays: number) => Promise<BridgeResponse<number>>;
  writeDiagnosticLog: (channel: string, message: string) => Promise<BridgeResponse<boolean>>;
  setWindowTitle: (title: string) => Promise<BridgeResponse<boolean>>;
  getStorageBreakdown: () => Promise<BridgeResponse<StorageBreakdown>>;
  /** 手动压实工作区历史库；旧宿主缺失时由 transport 探测禁用。 */
  compactWorkspaceHistory: (workspaceId: string) => Promise<BridgeResponse<WorkspaceCompactionResult>>;
  /** 手动清理工作区历史库备份；旧宿主缺失时由 transport 探测禁用。 */
  deleteWorkspaceBackup: (workspaceId: string) => Promise<BridgeResponse<WorkspaceBackupCleanupResult>>;
  /** 一键清空工具备份目录（保留骨架）；旧宿主缺失时由 transport 探测禁用。 */
  cleanupAllToolBackups: () => Promise<BridgeResponse<BackupCleanupResult>>;
  /** 按 mtime 清理过期工具备份（保留天数 1..365）；旧宿主缺失时由 transport 探测禁用。 */
  cleanupExpiredToolBackups: (retentionDays: number) => Promise<BridgeResponse<BackupCleanupResult>>;
  getRecentHostEvents: (limit?: number) => Promise<BridgeResponse<StorageEventDto[]>>;
  cleanupImageAttachments: (retentionDays?: number, dryRun?: boolean) => Promise<BridgeResponse<string>>;

  // Stage 02
  getNetworkSettings: () => Promise<BridgeResponse<GlobalNetworkSettings>>;
  saveNetworkSettings: (settings: GlobalNetworkSettings | string) => Promise<BridgeResponse<GlobalNetworkSettings>>;
  inspectSystemProxy: (probeTargetUrl?: string) => Promise<BridgeResponse<SystemProxySnapshot>>;
  testProxyConnectivity: (
    targetUrl?: string,
    overrideSettings?: GlobalNetworkSettings | string | null,
    provider?: ProviderConfig | string | null
  ) => Promise<BridgeResponse<ProxyConnectivityTestResult>>;
  getProvidersConfig: () => Promise<BridgeResponse<ProvidersConfigDocument>>;
  saveProvidersConfig: (doc: ProvidersConfigDocument | string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  upsertProvider: (provider: ProviderConfig | string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  deleteProvider: (providerId: string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  setActiveModel: (providerId: string, modelId: string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  /** 导出配置为单文件（不含密钥），返回落盘路径；取消返回 EXPORT_CANCELLED。 */
  exportProviders: (password: string) => Promise<BridgeResponse<string>>;
  /** 解密导出文件并生成导入清单（含 manifestToken）。 */
  decodeExportFile: (filePath: string, password: string) => Promise<BridgeResponse<ImportManifest>>;
  /** 按清单令牌应用导入：按 baseUrl 去重复写并合并用量。 */
  applyImport: (request: ApplyImportRequest | string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  /** 弹出原生文件对话框选择导出文件，仅返回路径。 */
  selectExportFileDialog: (initialPath?: string) => Promise<BridgeResponse<string | null>>;
  previewProviderResolution: (
    provider: ProviderConfig | string,
    modelId?: string,
    sessionId?: string,
    workspacePath?: string
  ) => Promise<BridgeResponse<ProviderEndpointPreviewDto>>;
  /** 供应商模型目录：拉取上游快照（只读，不落盘）。 */
  fetchProviderModels: (providerId: string) => Promise<BridgeResponse<FetchProviderModelsResult>>;
  /** 供应商模型目录：批量引入（写通路，后续阶段启用）。 */
  importDiscoveredModels: (req: ImportDiscoveredModelsRequest | string) => Promise<BridgeResponse<ProvidersConfigDocument>>;
  /** 供应商模型目录：批量忽视/取消忽视（写通路，后续阶段启用）。 */
  setDiscoveredModelsIgnored: (providerId: string, modelIds: string[], ignored: boolean) => Promise<BridgeResponse<boolean>>;

  // Stage 03
  startSessionRun: (request: UnifiedLlmRequestDto | string) => Promise<BridgeResponse<string>>;
  cancelSessionRun: (sessionId: string) => Promise<BridgeResponse<boolean>>;

  // Stage 06: Agent ReAct 编排
  startAgentTurn: (
    workspaceId: string,
    sessionId: string,
    userText: string,
    providerId?: string,
    modelId?: string,
    attachmentsJson?: string,
    requestId?: string
  ) => Promise<BridgeResponse<string>>;
  // need09-05：缩略图（只传缩略图不传原图，长边≤256px dataURL）
  getImageThumbnail: (workspaceId: string, sessionId: string, imageId: string) => Promise<BridgeResponse<string>>;
  // need09-06：问询回答提交（ticket 错返回 ASK_TICKET_MISMATCH）
  resolveAskUser: (sessionId: string, ticketId: string, answersJson: string) => Promise<BridgeResponse<boolean>>;
  // MCP 调用前确认提交（ticket 错返回 MCP_CONFIRM_TICKET_MISMATCH）
  resolveMcpConfirm: (sessionId: string, ticketId: string, approved: boolean) => Promise<BridgeResponse<boolean>>;

  // Stage 04: Workspace, Session & Budget
  getWorkspaces: () => Promise<BridgeResponse<WorkspaceInfo[]>>;
  addWorkspace: (rootPath: string, name?: string) => Promise<BridgeResponse<WorkspaceInfo>>;
  /** 设置工作区别名（纯前端视觉）；alias 传空串 = 清除别名。 */
  renameWorkspace: (workspaceId: string, alias?: string | null) => Promise<BridgeResponse<WorkspaceInfo>>;
  removeWorkspace: (workspaceId: string) => Promise<BridgeResponse<boolean>>;
  /** 显式双模式移除；旧入口只解绑，Purge 必须走这里并做能力探测。 */
  removeWorkspaceV2: (workspaceId: string, mode: 'unbind' | 'purge') => Promise<BridgeResponse<WorkspaceRemovalResultDto>>;
  browseWorkspaceFolder: (initialPath?: string) => Promise<BridgeResponse<string | null>>;
  getSessions: (workspaceId: string) => Promise<BridgeResponse<SessionMetadata[]>>;
  createSession: (workspaceId: string, title?: string, providerId?: string, modelId?: string) => Promise<BridgeResponse<SessionMetadata>>;
  getSessionMessages: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<UnifiedChatMessage[]>>;
  appendSessionMessage: (workspaceId: string, sessionId: string, message: UnifiedChatMessage | string) => Promise<BridgeResponse<boolean>>;
  updateSessionTitle: (workspaceId: string, sessionId: string, title: string) => Promise<BridgeResponse<boolean>>;
  generateSessionTitle: (
    workspaceId: string,
    sessionId: string,
    providerId?: string,
    modelId?: string,
    force?: boolean
  ) => Promise<BridgeResponse<string>>;
  /** 首轮取数直读（标题链路共用）。 */
  getFirstRoundTexts: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<FirstRoundTexts>>;
  setSessionPinned: (workspaceId: string, sessionId: string, isPinned: boolean) => Promise<BridgeResponse<boolean>>;
  deleteSession: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<boolean>>;
  /** 严格会话树删除；Partial 保留在 data 中，不归一为成功布尔值。 */
  deleteSessionV2: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<SessionDeletionResultDto>>;
  exportSessionMarkdown: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<string>>;
  getContextBudget: (
    providerId: string,
    modelId: string,
    workspaceId: string,
    sessionId: string
  ) => Promise<BridgeResponse<ContextBudgetStatusDto>>;
  // need05-03: /compact 上下文压缩
  compactSession: (
    workspaceId: string,
    sessionId: string,
    providerId?: string,
    modelId?: string,
    keepLastGroups?: number
  ) => Promise<BridgeResponse<CompactionResultDto>>;
  getCompactBackupList: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<string>>;
  // need06: 前置提示词可配化
  getPromptConfig: () => Promise<BridgeResponse<PromptConfigDocument>>;
  savePromptConfig: (config: PromptConfigDocument | string) => Promise<BridgeResponse<PromptConfigDocument>>;
  resetPromptConfig: (blockId?: string) => Promise<BridgeResponse<PromptConfigDocument>>;
  previewPrompt: (workspaceId: string) => Promise<BridgeResponse<PromptPreviewDto>>;
  // need08: 智能体行为配置（命令超时 + 工具轮次可配，0=无限）
  getAgentConfig: () => Promise<BridgeResponse<AgentConfigDocument>>;
  saveAgentConfig: (config: AgentConfigDocument | string) => Promise<BridgeResponse<AgentConfigDocument>>;
  resetAgentConfig: (field?: string) => Promise<BridgeResponse<AgentConfigDocument>>;
  // need13：子代理桥接
  getSubSessions: (ws: string, parent: string) => Promise<BridgeResponse<SessionMetadata[]>>;
  cancelSubAgent: (ws: string, sub: string) => Promise<BridgeResponse<boolean>>;
  cancelAgentTree: (main: string) => Promise<BridgeResponse<boolean>>;
  // need22-P2：cancelAgentTurn 为整树取消别名（后端 CancelAgentTurn 即调 CancelAgentTree；老调用保留）
  cancelAgentTurn: (sessionId: string) => Promise<BridgeResponse<boolean>>;
  getSubRuntime: (ws: string, parent: string) => Promise<BridgeResponse<SubRuntimeInfo>>;
  // need16：Goal + 子会话详情
  getGoal: (ws: string, sess: string) => Promise<BridgeResponse<SessionGoalDto>>;
  saveGoal: (ws: string, sess: string, goalJson: string) => Promise<BridgeResponse<SessionGoalDto>>;
  clearGoal: (ws: string, sess: string) => Promise<BridgeResponse<boolean>>;
  getSubSessionDetail: (ws: string, sub: string) => Promise<BridgeResponse<SubSessionDetailDto>>;
  getSubSessionMessages: (
    ws: string,
    sub: string,
    limit?: number,
    beforeMessageId?: string
  ) => Promise<BridgeResponse<UnifiedChatMessage[]>>;
  getPromptDiagnostics: (workspaceId: string, sessionId?: string) => Promise<BridgeResponse<PromptDiagnosticsDto>>;
  /** 历史能力探测：旧后端方法缺失时由 transport 归一为全部不支持。 */
  getHistoryCapabilities: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<HistoryCapabilities>>;
  truncateSessionHistory: (
    workspaceId: string,
    sessionId: string,
    anchorMessageId: string,
    removeAnchor: boolean
  ) => Promise<BridgeResponse<HistoryTruncateResultDto>>;
  healSessionHistory: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<HistoryHealResultDto>>;
  deleteSessionMessage: (workspaceId: string, sessionId: string, messageId: string) => Promise<BridgeResponse<HistoryDeleteResultDto>>;
  deleteSessionTurn: (
    workspaceId: string,
    sessionId: string,
    anchorMessageId: string
  ) => Promise<BridgeResponse<HistoryTurnDeleteResultDto>>;
  // need10：技能与记忆只读管理（查/开关/删除；无新建与编辑）
  listSkillMemory: (
    kind: SkillMemoryKind,
    scope: SkillMemoryScopeFilter,
    workspaceId?: string
  ) => Promise<BridgeResponse<SkillMemoryListItem[]>>;
  getSkillMemoryDetail: (
    kind: SkillMemoryKind,
    scope: SkillMemoryScope,
    name: string,
    workspaceId?: string
  ) => Promise<BridgeResponse<SkillMemoryDetail>>;
  setSkillMemoryEnabled: (
    kind: SkillMemoryKind,
    scope: SkillMemoryScope,
    name: string,
    enabled: boolean,
    workspaceId?: string
  ) => Promise<BridgeResponse<SkillMemoryOpResult>>;
  deleteSkillMemory: (
    kind: SkillMemoryKind,
    scope: SkillMemoryScope,
    name: string,
    workspaceId?: string
  ) => Promise<BridgeResponse<SkillMemoryOpResult>>;
  openSkillMemoryFolder: (
    kind: SkillMemoryKind,
    scope: SkillMemoryScope,
    name: string,
    workspaceId?: string
  ) => Promise<BridgeResponse<boolean>>;
  branchSession: (
    workspaceId: string,
    sourceSessionId: string,
    anchorMessageId: string,
    includeAnchor: boolean
  ) => Promise<BridgeResponse<SessionMetadata>>;
  // need12：用量分析（服务端聚合只读）
  getUsageFilterOptions: () => Promise<BridgeResponse<UsageFilterOptions>>;
  getUsageOverview: (filter: UsageFilter | string) => Promise<BridgeResponse<UsageOverview>>;
  getUsageTrend: (filter: UsageFilter | string, metric?: string) => Promise<BridgeResponse<UsageTrend>>;
  getUsageProviderShare: (filter: UsageFilter | string) => Promise<BridgeResponse<UsageProviderShareItem[]>>;
  queryUsagePage: (filter: UsageFilter | string, page: number, pageSize: number) => Promise<BridgeResponse<UsagePage>>;
  getUsageDbStatus: () => Promise<BridgeResponse<UsageDbStatus>>;
  getTimelineSummary: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<TurnSummary[]>>;
  getBlockContents: (workspaceId: string, sessionId: string, blockIds: string[]) => Promise<BridgeResponse<TimelineBlockContentsResponse>>;
  getToolResult: (workspaceId: string, sessionId: string, turnId: string, callId: string) => Promise<BridgeResponse<TimelineToolResult>>;
  getTurnBlockIds: (workspaceId: string, sessionId: string, turnId: string) => Promise<BridgeResponse<string[]>>;
  getLastActive: () => Promise<BridgeResponse<UiActiveState>>;
  setLastActive: (workspaceId: string, sessionId: string) => Promise<BridgeResponse<boolean>>;
  getAppearance: () => Promise<BridgeResponse<AppearanceSettingsDto>>;
  setAppearance: (settingsJson: string) => Promise<BridgeResponse<boolean>>;
  // 插件系统固定桥方法（旧宿主缺方法时由域 API 走 supports 降级）
  listPlugins: () => Promise<BridgeResponse<PluginListItem[]>>;
  getPluginDetail: (id: string) => Promise<BridgeResponse<PluginDetail>>;
  setPluginEnabled: (id: string, enabled: boolean) => Promise<BridgeResponse<PluginOpResult>>;
  uninstallPlugin: (id: string) => Promise<BridgeResponse<PluginOpResult>>;
  listPluginMethods: () => Promise<BridgeResponse<PluginMethodView[]>>;
  invokePluginMethod: (method: string, argsJson: string) => Promise<BridgeResponse<unknown>>;
  /** 弹出原生对话框选择插件包（zip）；取消返回 data 为 null。 */
  selectPluginPackageDialog: (initialPath?: string) => Promise<BridgeResponse<string | null>>;
  /** 安装前预检：权限/命令/依赖提示，供用户二次确认。 */
  previewPluginInstall: (sourcePath: string) => Promise<BridgeResponse<PluginInstallPlan>>;
  /** 本地安装插件包（默认停用）。 */
  installPlugin: (sourcePath: string) => Promise<BridgeResponse<PluginOpResult>>;
  // MCP 服务器管理（旧宿主缺方法时由域 API 走 supports 降级）
  listMcpServers: () => Promise<BridgeResponse<McpServerListItem[]>>;
  getMcpServerDetail: (id: string) => Promise<BridgeResponse<McpServerDetail>>;
  upsertMcpServer: (configJson: string) => Promise<BridgeResponse<McpOpResult>>;
  removeMcpServer: (id: string) => Promise<BridgeResponse<McpOpResult>>;
  setMcpServerEnabled: (id: string, enabled: boolean) => Promise<BridgeResponse<McpOpResult>>;
  listMcpTools: (id: string) => Promise<BridgeResponse<McpToolView[]>>;
  refreshMcpServer: (id: string) => Promise<BridgeResponse<McpOpResult>>;

  // 空间会话桥方法：签名冻结，宿主实现与编排在后续阶段落地。
  createSpaceSession: (request: SpaceSessionCreateRequest) => Promise<BridgeResponse<SpaceInstanceDto>>;
  listSpaceSessions: () => Promise<BridgeResponse<SpaceInstanceDto[]>>;
  getSpaceConfig: (sessionId: string) => Promise<BridgeResponse<SpaceConfigDto>>;
  saveSpaceConfig: (request: SaveSpaceConfigRequest) => Promise<BridgeResponse<SpaceConfigDto>>;
  previewSpacePrompt: (request: PreviewSpacePromptRequest) => Promise<BridgeResponse<SpacePromptPreviewDto>>;
  branchSpaceSession: (request: BranchSpaceSessionRequest) => Promise<BridgeResponse<SpaceBranchResult>>;

  // 角色卡导入（后端弹出文件选择器，解析 PNG/JSON，返回预览）
  importRoleplayCard: () => Promise<BridgeResponse<CardPreviewDto>>;
}

/** 角色卡导入预览结果：只承载摘要，绝不产出卡标识（坏卡不得落到 activeCardId）。 */
export interface CardPreviewDto {
  ok: boolean;
  reason?: string;
  name?: string;
  personalityFields?: Readonly<Record<string, string>>;
}
