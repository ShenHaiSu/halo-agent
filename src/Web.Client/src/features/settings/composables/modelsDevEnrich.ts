import type { DiscoveredProviderModel, ModelConfig } from '@shared/bridge/hostBridge';
import { formatK } from './providerOptions';

/** P2 models.dev 富化展示与一键采用（只读展示 + 显式采用；protocol 永远手动）。
 * 与 `shared/bridge/api/normalize.ts` 同口径：置信度白名单 exact/suffix/canonical/family，其余回退 none；
 * 旧后端缺字段 → none/无 badge，不白屏。 */
export type EnrichConfidence = 'exact' | 'suffix' | 'canonical' | 'family' | 'none';

export function enrichConfidenceOf(m: Pick<DiscoveredProviderModel, 'matchConfidence'> | null | undefined): EnrichConfidence {
  const s = String((m as { matchConfidence?: unknown } | null | undefined)?.matchConfidence ?? '')
    .trim()
    .toLowerCase();
  if (s === 'exact' || s === 'suffix' || s === 'canonical' || s === 'family') return s;
  return 'none';
}

/** 是否有一条以上可采用的建议值（显示 badge/按钮的前置条件）。 */
export function hasEnrichSuggestion(m: DiscoveredProviderModel): boolean {
  if (typeof m.suggestedContextTokens === 'number' && Number.isFinite(m.suggestedContextTokens)) return true;
  if (typeof m.suggestedOutputTokens === 'number' && Number.isFinite(m.suggestedOutputTokens)) return true;
  if (m.suggestedVision === true) return true;
  if (m.suggestedTemperatureNull === true) return true;
  if (typeof m.displayNameHint === 'string' && m.displayNameHint.trim()) return true;
  return false;
}

/** badge 是否可见：none 永不显示；有置信度但无建议值也不显示（空 badge）。 */
export function showEnrichBadge(m: DiscoveredProviderModel): boolean {
  if (enrichConfidenceOf(m) === 'none') return false;
  return enrichBadgeParts(m).length > 0;
}

/** badge 文案部件：上下文 · 输出 · 多模态 · 温度建议 · 置信度/参考提示。
 * 无建议值时返回空（不单挂置信度，避免空 badge）。 */
export function enrichBadgeParts(m: DiscoveredProviderModel): string[] {
  const parts: string[] = [];
  if (typeof m.suggestedContextTokens === 'number' && Number.isFinite(m.suggestedContextTokens)) {
    parts.push(formatK(m.suggestedContextTokens));
  }
  if (typeof m.suggestedOutputTokens === 'number' && Number.isFinite(m.suggestedOutputTokens)) {
    parts.push(`Out ${formatK(m.suggestedOutputTokens)}`);
  }
  if (m.suggestedVision === true) parts.push('👁多模态');
  if (m.suggestedTemperatureNull === true) parts.push('🌡建议留空');
  if (!parts.length) return parts;
  const c = enrichConfidenceOf(m);
  if (c === 'exact' || c === 'suffix') parts.push(`(${c})`);
  else if (c === 'family' || c === 'canonical') parts.push('疑似同系列，仅供参考');
  return parts;
}

export function enrichBadgeText(m: DiscoveredProviderModel): string {
  return enrichBadgeParts(m).join(' · ');
}

/** badge 颜色：exact/suffix 走 success；family/canonical 走 warning（琥珀色参考提示）。 */
export function enrichBadgeType(m: DiscoveredProviderModel): 'success' | 'warning' {
  const c = enrichConfidenceOf(m);
  return c === 'family' || c === 'canonical' ? 'warning' : 'success';
}

/** badge 悬浮提示：建议来源（命中 provider id）与协议手动确认红线。 */
export function enrichTitle(m: DiscoveredProviderModel): string {
  const src = typeof m.matchSource === 'string' && m.matchSource.trim() ? m.matchSource.trim() : 'models.dev';
  return `建议来自 ${src}；models.dev 无协议信息，协议需手动确认`;
}

/** 是否可采用：exact/suffix 直接点；family/canonical 需二次确认；none 不可点。 */
export function canAdopt(m: DiscoveredProviderModel): boolean {
  const c = enrichConfidenceOf(m);
  if (c === 'none') return false;
  return hasEnrichSuggestion(m);
}

/** 是否仅供参考（需二次确认才可采用）。 */
export function isReferenceOnly(m: DiscoveredProviderModel): boolean {
  const c = enrichConfidenceOf(m);
  return c === 'family' || c === 'canonical';
}

/** 一键采用：把 Discovered 建议值写入 ModelConfig 草稿，返回变更字段名。
 * 不变量：protocol 永不触碰（models.dev 无协议信息）；vision 只开不关（不主动关用户已开的）；
 * temperature 仅在建议留空时置 null；displayName 仅在草稿未改名（空或等于 id）时填入 hint。 */
export function applyEnrichSuggestion(draft: ModelConfig, disc: DiscoveredProviderModel): string[] {
  const changed: string[] = [];
  const hint = typeof disc.displayNameHint === 'string' ? disc.displayNameHint.trim() : '';
  const curName = String(draft.displayName ?? '').trim();
  const curId = String(draft.id ?? '').trim();
  if (hint && (curName === '' || curName === curId)) {
    draft.displayName = hint;
    changed.push('displayName');
  }
  if (typeof disc.suggestedContextTokens === 'number' && Number.isFinite(disc.suggestedContextTokens) && disc.suggestedContextTokens > 0) {
    draft.maxContextTokens = Math.trunc(disc.suggestedContextTokens);
    changed.push('maxContextTokens');
  }
  if (typeof disc.suggestedOutputTokens === 'number' && Number.isFinite(disc.suggestedOutputTokens) && disc.suggestedOutputTokens > 0) {
    draft.maxOutputTokens = Math.min(256000, Math.trunc(disc.suggestedOutputTokens));
    changed.push('maxOutputTokens');
  }
  if (disc.suggestedVision === true && draft.supportsVision !== true) {
    draft.supportsVision = true;
    changed.push('supportsVision');
  }
  if (disc.suggestedTemperatureNull === true) {
    draft.temperature = null;
    changed.push('temperature');
  }
  return changed;
}
