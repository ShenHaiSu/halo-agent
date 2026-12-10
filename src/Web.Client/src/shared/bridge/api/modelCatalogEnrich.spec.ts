// @vitest-environment node
/** P2 富化归一单测：透传/脏值回退/旧后端缺字段不白屏。 */
import { describe, expect, it } from 'vitest';
import { normalizeBridgePayload, normalizeCatalogDto } from './normalize';
import type { BridgeResponse, FetchProviderModelsResult } from '../protocol/types';

function wrap(models: unknown[], extra?: Record<string, unknown>): BridgeResponse<FetchProviderModelsResult> {
  return {
    ok: true,
    data: {
      providerId: 'p',
      modelsUrl: 'https://api.openai.com/v1/models',
      effectiveProxySummary: 'DIRECT',
      elapsedMs: 1,
      models: models as never,
      ...(extra as object),
    } as FetchProviderModelsResult,
  };
}

describe('normalizeCatalogDto 富化透传（P2）', () => {
  it('新后端字段逐个透传', () => {
    const res = normalizeCatalogDto(
      wrap([
        {
          id: 'gpt-4o',
          ownedBy: 'openai',
          created: 1626777600,
          state: 'new',
          existsEnabled: false,
          displayNameHint: 'GPT-4o',
          suggestedContextTokens: 128000,
          suggestedOutputTokens: 16384,
          suggestedVision: true,
          suggestedTemperatureNull: true,
          matchConfidence: 'exact',
          matchSource: 'openai',
        },
      ])
    );
    const m = res.data!.models[0];
    expect(m.displayNameHint).toBe('GPT-4o');
    expect(m.suggestedContextTokens).toBe(128000);
    expect(m.suggestedOutputTokens).toBe(16384);
    expect(m.suggestedVision).toBe(true);
    expect(m.suggestedTemperatureNull).toBe(true);
    expect(m.matchConfidence).toBe('exact');
    expect(m.matchSource).toBe('openai');
  });

  it('脏值回退：字符串数字/假布尔/空白串/非法置信度一律回退', () => {
    const res = normalizeCatalogDto(
      wrap([
        {
          id: 'm1',
          state: 'new',
          displayNameHint: '   ',
          suggestedContextTokens: '128000',
          suggestedOutputTokens: Number.NaN,
          suggestedVision: 1,
          suggestedTemperatureNull: false,
          matchConfidence: 'EXACT-ish',
          matchSource: '',
        },
      ])
    );
    const m = res.data!.models[0];
    expect(m.displayNameHint).toBeUndefined();
    expect(m.suggestedContextTokens).toBeUndefined();
    expect(m.suggestedOutputTokens).toBeUndefined();
    expect(m.suggestedVision).toBeUndefined();
    expect(m.suggestedTemperatureNull).toBeUndefined();
    expect(m.matchConfidence).toBe('none');
    expect(m.matchSource).toBeUndefined();
  });

  it('旧后端缺字段不白屏：无 badge 且顶层指标回退', () => {
    const res = normalizeCatalogDto(wrap([{ id: 'gpt-4o', state: 'new' }]));
    const m = res.data!.models[0];
    expect(m.matchConfidence).toBe('none');
    expect(m.suggestedContextTokens).toBeUndefined();
    expect(res.data!.enrichedCount).toBe(0);
    expect(res.data!.enrichElapsedMs).toBe(0);
    expect(res.data!.modelsDevStale).toBe(false);
  });

  it('小驼峰转写后归一仍透传（P1 桥联调口径）', () => {
    const raw = normalizeBridgePayload<{ ok: boolean; data: Record<string, unknown> }>({
      Ok: true,
      Data: {
        ProviderId: 'p',
        ModelsUrl: 'https://api.openai.com/v1/models',
        EffectiveProxySummary: 'DIRECT',
        ElapsedMs: 3,
        EnrichedCount: 1,
        ModelsDevStale: true,
        Models: [
          {
            Id: 'gpt-4o',
            State: 'new',
            SuggestedContextTokens: 128000,
            MatchConfidence: 'Suffix',
          },
        ],
      },
    });
    const res = normalizeCatalogDto(raw as unknown as BridgeResponse<FetchProviderModelsResult>);
    expect(res.data!.enrichedCount).toBe(1);
    expect(res.data!.modelsDevStale).toBe(true);
    expect(res.data!.models[0].suggestedContextTokens).toBe(128000);
    expect(res.data!.models[0].matchConfidence).toBe('suffix');
  });
});
