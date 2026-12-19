import { describe, expect, it } from 'vitest';
import type { SpaceConfigSnapshot } from './spaceConfig';
import { canCompleteConfig, deriveConfigState, missingConfigSections } from './spaceConfig';

const snapshot = (overrides: Partial<SpaceConfigSnapshot> = {}): SpaceConfigSnapshot => ({
  activeCardId: 'card_a',
  setupComplete: false,
  cardLocked: false,
  cardParseable: true,
  worldbookConfirmed: true,
  eventConfirmed: true,
  worldbookSource: 'inherited',
  hitCount: 2,
  trimCount: 1,
  cardDisplayName: '角色',
  cardAvatarRef: 'ref',
  cardTagsJson: '["tag"]',
  cardNote: '备注',
  personalityFields: { description: '友善' },
  ...overrides,
});

describe('配置态判据', () => {
  it('锁定标记优先于完成标记与卡存在性，呈现只读锁定态', () => {
    expect(deriveConfigState(snapshot({ cardLocked: true, setupComplete: true }))).toBe('locked');
    expect(deriveConfigState(snapshot({ cardLocked: true }))).toBe('locked');
  });

  it('已完成且未锁定时呈现就绪态', () => {
    expect(deriveConfigState(snapshot({ setupComplete: true }))).toBe('ready');
  });

  it('有卡但未完成呈现配置中态', () => {
    expect(deriveConfigState(snapshot())).toBe('configuring');
  });

  it('无卡且未完成呈现未配置态', () => {
    expect(deriveConfigState(snapshot({ activeCardId: null }))).toBe('unconfigured');
    expect(deriveConfigState(snapshot({ activeCardId: '' }))).toBe('unconfigured');
  });
});

describe('未完成分区清单', () => {
  it('三项齐全时返回空清单', () => {
    expect(missingConfigSections(snapshot())).toEqual([]);
  });

  it('卡为空或不可解析时标记卡分区未完成', () => {
    expect(missingConfigSections(snapshot({ activeCardId: null }))).toContain('card');
    expect(missingConfigSections(snapshot({ cardParseable: false }))).toContain('card');
  });

  it('世界书未确认时标记世界书分区未完成', () => {
    expect(missingConfigSections(snapshot({ worldbookConfirmed: false }))).toEqual(['worldbook']);
  });

  it('事件未确认时标记事件分区未完成', () => {
    expect(missingConfigSections(snapshot({ eventConfirmed: false }))).toEqual(['event']);
  });

  it('多项未完成时按卡、世界书、事件顺序返回', () => {
    expect(missingConfigSections(snapshot({ activeCardId: null, worldbookConfirmed: false, eventConfirmed: false }))).toEqual([
      'card',
      'worldbook',
      'event',
    ]);
  });
});

describe('配置完成判据', () => {
  it('卡非空可解析且两项确认齐全时允许完成', () => {
    expect(canCompleteConfig(snapshot())).toBe(true);
  });

  it('卡为空或不可解析时不允许完成', () => {
    expect(canCompleteConfig(snapshot({ activeCardId: null }))).toBe(false);
    expect(canCompleteConfig(snapshot({ cardParseable: false }))).toBe(false);
  });

  it('世界书可空但仍需显式确认，未确认不允许完成', () => {
    expect(canCompleteConfig(snapshot({ worldbookSource: 'none', worldbookConfirmed: false }))).toBe(false);
    expect(canCompleteConfig(snapshot({ worldbookSource: 'none', worldbookConfirmed: true }))).toBe(true);
  });

  it('事件可空但仍需显式确认，未确认不允许完成', () => {
    expect(canCompleteConfig(snapshot({ eventConfirmed: false }))).toBe(false);
  });
});
