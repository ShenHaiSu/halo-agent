/** need21-F02: 桥接归一化（旧 client.ts normalize* + payload 归一原样迁移，行为不变）。 */
import type { BridgeResponse } from '../protocol/types';
import type {
  AgentConfigDocument,
  CatalogModelState,
  FetchProviderModelsResult,
  GlobalNetworkSettings,
  GlobalProxyMode,
  LlmProtocolType,
  ProviderApiKeySlot,
  PromptConfigDocument,
  ProviderProxyMode,
  ProvidersConfigDocument,
} from '../protocol/types';
import { normalizeVisionFlag } from '../protocol/types';

export function normalizeGlobalProxyMode(raw: unknown): GlobalProxyMode {
  if (raw === 1 || String(raw).toLowerCase() === 'custom') return 'Custom';
  if (raw === 2 || String(raw).toLowerCase() === 'none') return 'None';
  return 'System';
}

export function normalizeProviderProxyMode(raw: unknown): ProviderProxyMode {
  if (raw === 1 || String(raw).toLowerCase() === 'none') return 'None';
  if (raw === 2 || String(raw).toLowerCase() === 'custom') return 'Custom';
  return 'Inherit';
}

export function normalizeLlmProtocol(raw: unknown): LlmProtocolType {
  if (raw === 1 || String(raw).toLowerCase() === 'resp' || String(raw).toLowerCase() === 'responses') {
    return 'resp';
  }
  return 'chat';
}

export function normalizeNetworkSettingsDto(res: BridgeResponse<GlobalNetworkSettings>): BridgeResponse<GlobalNetworkSettings> {
  if (res.data) {
    res.data.mode = normalizeGlobalProxyMode(res.data.mode);
    if (!res.data.customProxy) {
      res.data.customProxy = {
        scheme: 'http',
        host: '127.0.0.1',
        port: 7890,
        requiresAuth: false,
        bypassList: 'localhost;127.*;10.*;192.168.*',
        bypassOnLocal: true,
      };
    }
  }
  return res;
}

export function normalizeProvidersDocDto(res: BridgeResponse<ProvidersConfigDocument>): BridgeResponse<ProvidersConfigDocument> {
  if (res.data && Array.isArray(res.data.providers)) {
    res.data.providers = res.data.providers.map((p) => ({
      ...p,
      proxyMode: normalizeProviderProxyMode(p.proxyMode),
      apiKeySlots: normalizeApiKeySlots(p.apiKeySlots),
      activeKeyId: typeof p.activeKeyId === 'string' && p.activeKeyId.trim() ? p.activeKeyId : null,
      customHeaders: Array.isArray(p.customHeaders) ? p.customHeaders : [],
      models: Array.isArray(p.models)
        ? p.models.map((m) => {
            const mm = { ...m, protocol: normalizeLlmProtocol(m.protocol) };
            normalizeVisionFlag(mm as unknown as Record<string, unknown>);
            return mm;
          })
        : [],
    }));
  }
  return res;
}

/** 目录快照归一：id 修整去空、非法状态回退新增、按 id 排序。
 * P2 富化透传：白名单重建会丢新字段，故 7 个建议字段逐个类型守卫后透传；
 * 脏值/缺字段回退（数字 Number.isFinite、布尔 ===true、字符串 trim 非空、置信度白名单四值回退 none），
 * 旧后端（无富化字段）归一后无 badge 且不白屏。 */
export function normalizeCatalogDto(res: BridgeResponse<FetchProviderModelsResult>): BridgeResponse<FetchProviderModelsResult> {
  if (res.data && Array.isArray(res.data.models)) {
    const cleaned = [];
    for (const raw of res.data.models) {
      const id = String(raw?.id ?? '').trim();
      if (!id) continue;
      const state: CatalogModelState = raw?.state === 'existing' || raw?.state === 'ignored' ? raw.state : 'new';
      cleaned.push({
        id,
        ownedBy: typeof raw?.ownedBy === 'string' ? raw.ownedBy : null,
        created: typeof raw?.created === 'number' && raw.created > 0 ? raw.created : null,
        state,
        existsEnabled: raw?.existsEnabled === true,
        displayNameHint: trimmedOrUndefined(raw?.displayNameHint),
        suggestedContextTokens: finiteIntOrUndefined(raw?.suggestedContextTokens),
        suggestedOutputTokens: finiteIntOrUndefined(raw?.suggestedOutputTokens),
        suggestedVision: trueOrUndefined(raw?.suggestedVision),
        suggestedTemperatureNull: trueOrUndefined(raw?.suggestedTemperatureNull),
        matchConfidence: normalizeEnrichConfidence(raw?.matchConfidence),
        matchSource: trimmedOrUndefined(raw?.matchSource),
      });
    }
    cleaned.sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
    res.data.models = cleaned;
    res.data.enrichedCount = finiteIntOrDefault(res.data.enrichedCount, 0);
    res.data.enrichElapsedMs = finiteIntOrDefault(res.data.enrichElapsedMs, 0);
    res.data.modelsDevStale = res.data.modelsDevStale === true;
  }
  return res;
}

/** P2 富化守卫：仅有限数字透传（取整），其余回退 undefined（无建议）。 */
function finiteIntOrUndefined(raw: unknown): number | undefined {
  if (typeof raw !== 'number' || !Number.isFinite(raw)) return undefined;
  return Math.trunc(raw);
}

/** P2 富化守卫：有限数字取整，缺字段/脏值回退 fallback（顶层指标旧后端兼容）。 */
function finiteIntOrDefault(raw: unknown, fallback: number): number {
  if (typeof raw !== 'number' || !Number.isFinite(raw)) return fallback;
  return Math.trunc(raw);
}

/** P2 富化守卫：布尔只认 ===true（后端只下发 true；false/缺失一律无建议）。 */
function trueOrUndefined(raw: unknown): true | undefined {
  return raw === true ? true : undefined;
}

/** P2 富化守卫：字符串 trim 非空才透传。 */
function trimmedOrUndefined(raw: unknown): string | undefined {
  if (typeof raw !== 'string') return undefined;
  const t = raw.trim();
  return t ? t : undefined;
}

/** P2 富化守卫：置信度白名单 exact/suffix/canonical/family，其余（含缺字段）回退 none。 */
function normalizeEnrichConfidence(raw: unknown): 'exact' | 'suffix' | 'canonical' | 'family' | 'none' {
  const s = typeof raw === 'string' ? raw.trim().toLowerCase() : '';
  if (s === 'exact' || s === 'suffix' || s === 'canonical' || s === 'family') return s;
  return 'none';
}

function normalizeApiKeySlots(raw: unknown): ProviderApiKeySlot[] {
  if (!Array.isArray(raw)) return [];
  const cleaned: ProviderApiKeySlot[] = [];
  for (const item of raw) {
    if (item == null || typeof item !== 'object') continue;
    const r = item as Record<string, unknown>;
    const id = typeof r.id === 'string' && r.id.trim() ? r.id : '';
    const alias = typeof r.alias === 'string' ? r.alias : '';
    cleaned.push({
      id,
      alias,
      keyEncrypted: typeof r.keyEncrypted === 'string' ? r.keyEncrypted : '',
      key: typeof r.key === 'string' ? (r.key as string) : null,
      keyMasked: typeof r.keyMasked === 'string' ? (r.keyMasked as string) : null,
      hasKey: typeof r.hasKey === 'boolean' ? (r.hasKey as boolean) : null,
      createdAtUtc: typeof r.createdAtUtc === 'string' ? (r.createdAtUtc as string) : new Date(0).toISOString(),
    });
  }
  return cleaned;
}

export function normalizeVersionedBaseUrlClient(baseUrl: string): string {
  const trimmed = (baseUrl || 'https://api.openai.com/v1').trim();
  const withScheme = trimmed.includes('://') ? trimmed : `https://${trimmed}`;
  if (withScheme.endsWith('#')) {
    return withScheme.slice(0, -1).replace(/\/+$/, '');
  }
  const clean = withScheme.replace(/\/+$/, '');
  if (clean.toLowerCase().endsWith('/v1')) {
    return clean;
  }
  return `${clean}/v1`;
}

function toCamelKey(key: string): string {
  if (!key) return key;
  return key.charAt(0).toLowerCase() + key.slice(1);
}

export function normalizeBridgePayload<T>(input: any, preserveDictionaryKeys = false): T {
  // CefSharp 会把 C# DateTime 转成 JS Date（typeof object）。旧实现直接 Object.entries(Date)
  // → {}，导致 updatedAtUtc 回传变成 {"updatedAtUtc":{}}，后端 STJ 报 Unsupported token StartObject。
  // 此处优先还原为 ISO 字符串，保证往返契约始终是 string。
  if (input instanceof Date) {
    return (Number.isNaN(input.getTime()) ? new Date().toISOString() : input.toISOString()) as unknown as T;
  }
  if (input === null || input === undefined || typeof input !== 'object') {
    return input as T;
  }
  if (Array.isArray(input)) {
    return input.map((item) => normalizeBridgePayload(item, false)) as unknown as T;
  }
  const result: Record<string, any> = {};
  for (const [key, value] of Object.entries(input)) {
    const outKey = preserveDictionaryKeys ? key : toCamelKey(key);
    const isStringDictionary = outKey === 'resolvedHeaders';
    result[outKey] = normalizeBridgePayload(value, isStringDictionary);
  }
  return result as T;
}

/** need06：保存前把 updatedAtUtc 归一为 ISO 字符串。CefSharp 回传的 Date / 已损坏的 {} / 数字时间戳全部在此消化，后端只收干净 string。 */
export function sanitizePromptConfigForSave(config: PromptConfigDocument | string): string {
  if (typeof config === 'string') {
    return config;
  }
  const raw = config as unknown as Record<string, unknown>;
  const copy: Record<string, unknown> = { ...raw };
  copy.updatedAtUtc = toIsoDateString(raw.updatedAtUtc);
  return JSON.stringify(copy);
}
/** need08：同 need06 归一逻辑，智能体行为配置保存前把 updatedAtUtc 归一为 ISO 字符串。 */
export function sanitizeAgentConfigForSave(config: AgentConfigDocument | string): string {
  if (typeof config === 'string') {
    return config;
  }
  const raw = config as unknown as Record<string, unknown>;
  const copy: Record<string, unknown> = { ...raw };
  copy.updatedAtUtc = toIsoDateString(raw.updatedAtUtc);
  return JSON.stringify(copy);
}

function toIsoDateString(v: unknown): string {
  if (typeof v === 'string' && v.trim()) {
    const t = Date.parse(v);
    // 能解析就原样保留（后端 STJ 只认 ISO）；解析不了就用现在时间兜底，避免把垃圾发给后端。
    return Number.isNaN(t) ? new Date().toISOString() : v;
  }
  if (v instanceof Date && !Number.isNaN(v.getTime())) {
    return v.toISOString();
  }
  if (typeof v === 'number' && Number.isFinite(v)) {
    // 10 位按秒、13 位按毫秒换算成 ISO
    const ms = v >= 100_000_000_000 ? v : v * 1000;
    const d = new Date(ms);
    return Number.isNaN(d.getTime()) ? new Date().toISOString() : d.toISOString();
  }
  // {} / null / undefined / 其他：直接用当前时间，后端 Save 会再归一为 UtcNow
  return new Date().toISOString();
}
