/** 供应商模型目录桥协议类型（单源：上游 ownedBy/created 仅展示，禁逻辑）。 */
export type CatalogModelState = 'new' | 'existing' | 'ignored';

/** P2 models.dev 富化置信度：exact/suffix 可直接采用；canonical/family 仅供参考（需二次确认）；none 无建议。 */
export type ModelsDevMatchConfidence = 'exact' | 'suffix' | 'canonical' | 'family' | 'none';

export interface DiscoveredProviderModel {
  id: string;
  ownedBy?: string | null;
  created?: number | null;
  state: CatalogModelState;
  existsEnabled?: boolean;
  /** P2 富化建议字段（全部可选；旧后端缺失时归一回退，不白屏）。 */
  displayNameHint?: string | null;
  suggestedContextTokens?: number | null;
  suggestedOutputTokens?: number | null;
  suggestedVision?: boolean | null;
  suggestedTemperatureNull?: boolean | null;
  matchConfidence?: ModelsDevMatchConfidence | string | null;
  matchSource?: string | null;
}

export interface FetchProviderModelsResult {
  providerId: string;
  modelsUrl: string;
  effectiveProxySummary: string;
  elapsedMs: number;
  models: DiscoveredProviderModel[];
  /** P2 富化指标（全部可选；旧后端缺失时归一为 0/false）。 */
  enrichedCount?: number | null;
  enrichElapsedMs?: number | null;
  modelsDevStale?: boolean | null;
}

export interface ImportDiscoveredModelsRequest {
  providerId: string;
  modelIds: string[];
  /** P3 建议快照：P2 看到的建议原样回传；旧后端缺此字段不白屏（后端缺失按无建议处理）。 */
  suggestions?: Record<string, ModelsDevSuggestion> | null;
}

/** P3 建议快照条目：与 Discovered 建议 5 件套同源 + 置信度；仅活在快照与请求中。 */
export interface ModelsDevSuggestion {
  displayNameHint?: string | null;
  suggestedContextTokens?: number | null;
  suggestedOutputTokens?: number | null;
  suggestedVision?: boolean | null;
  suggestedTemperatureNull?: boolean | null;
  matchConfidence?: ModelsDevMatchConfidence | string | null;
  matchSource?: string | null;
}
