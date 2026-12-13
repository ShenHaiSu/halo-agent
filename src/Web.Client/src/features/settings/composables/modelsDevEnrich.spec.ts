/** P2 富化展示与一键采用单测：badge 文案/颜色/二次确认口径 + 草稿写入不变量（protocol 永不动）。 */
import { describe, expect, it } from 'vitest';
import type { DiscoveredProviderModel, ModelConfig } from '@shared/bridge/hostBridge';
import {
  applyEnrichSuggestion,
  canAdopt,
  enrichBadgeText,
  enrichBadgeType,
  enrichConfidenceOf,
  hasEnrichSuggestion,
  isReferenceOnly,
  showEnrichBadge,
} from './modelsDevEnrich';

function disc(over: Partial<DiscoveredProviderModel> = {}): DiscoveredProviderModel {
  return { id: 'gpt-4o', state: 'new', ...over };
}

function draft(over: Partial<ModelConfig> = {}): ModelConfig {
  return {
    id: 'gpt-4o',
    displayName: 'gpt-4o',
    protocol: 'chat',
    maxContextTokens: 128000,
    maxOutputTokens: 4096,
    temperature: 0.2,
    enabled: true,
    supportsVision: false,
    maxImagesPerTurn: 4,
    visionDetail: 'high',
    includeReasoningInHistory: true,
    ...over,
  } as ModelConfig;
}

describe('modelsDevEnrich 展示口径', () => {
  it('exact 行 badge 含数字与置信度', () => {
    const m = disc({ suggestedContextTokens: 128000, suggestedOutputTokens: 16384, matchConfidence: 'exact' });
    expect(showEnrichBadge(m)).toBe(true);
    expect(enrichBadgeText(m)).toContain('125K');
    expect(enrichBadgeText(m)).toContain('Out 16K');
    expect(enrichBadgeText(m)).toContain('(exact)');
    expect(enrichBadgeType(m)).toBe('success');
    expect(canAdopt(m)).toBe(true);
    expect(isReferenceOnly(m)).toBe(false);
  });

  it('family/canonical 走琥珀色参考提示且需二次确认', () => {
    const m = disc({ suggestedContextTokens: 200000, matchConfidence: 'family' });
    expect(showEnrichBadge(m)).toBe(true);
    expect(enrichBadgeText(m)).toContain('疑似同系列，仅供参考');
    expect(enrichBadgeType(m)).toBe('warning');
    expect(canAdopt(m)).toBe(true);
    expect(isReferenceOnly(m)).toBe(true);
  });

  it('none/无建议值不显示 badge 且不可点', () => {
    expect(showEnrichBadge(disc({ matchConfidence: 'none' }))).toBe(false);
    expect(showEnrichBadge(disc({ matchConfidence: 'exact' }))).toBe(false);
    expect(canAdopt(disc({ matchConfidence: 'none' }))).toBe(false);
    expect(hasEnrichSuggestion(disc({ matchConfidence: 'none' }))).toBe(false);
  });

  it('非法置信度回退 none', () => {
    expect(enrichConfidenceOf(disc({ matchConfidence: 'whatever' }))).toBe('none');
    expect(enrichConfidenceOf(disc({}))).toBe('none');
    expect(enrichConfidenceOf(null)).toBe('none');
  });
});

describe('applyEnrichSuggestion 草稿写入', () => {
  it('exact 建议写入对应字段且 protocol 不变', () => {
    const d = draft({ protocol: 'resp' });
    const changed = applyEnrichSuggestion(
      d,
      disc({
        displayNameHint: 'GPT-4o',
        suggestedContextTokens: 128000,
        suggestedOutputTokens: 16384,
        suggestedVision: true,
        suggestedTemperatureNull: true,
        matchConfidence: 'exact',
      })
    );
    expect(d.maxContextTokens).toBe(128000);
    expect(d.maxOutputTokens).toBe(16384);
    expect(d.supportsVision).toBe(true);
    expect(d.temperature).toBeNull();
    expect(d.displayName).toBe('GPT-4o');
    expect(d.protocol).toBe('resp');
    expect(changed).toContain('maxContextTokens');
  });

  it('vision 只开不关：已开保持，已关才开', () => {
    const opened = draft({ supportsVision: true });
    applyEnrichSuggestion(opened, disc({ matchConfidence: 'exact' }));
    expect(opened.supportsVision).toBe(true);
  });

  it('displayName 已改名不覆盖', () => {
    const d = draft({ displayName: '我的别名' });
    applyEnrichSuggestion(d, disc({ displayNameHint: 'GPT-4o', matchConfidence: 'exact' }));
    expect(d.displayName).toBe('我的别名');
  });

  it('output 超限钳制 256000', () => {
    const d = draft();
    applyEnrichSuggestion(d, disc({ suggestedOutputTokens: 999999, matchConfidence: 'exact' }));
    expect(d.maxOutputTokens).toBe(256000);
  });
});
