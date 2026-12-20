import { describe, expect, it } from 'vitest';
import { parseCardPreview } from './cardPreview';

describe('角色卡导入预览', () => {
  it('好卡产出名称与人格字段摘要，且结果不含卡标识', () => {
    const result = parseCardPreview(
      JSON.stringify({
        name: '小雨',
        description: '温柔的助手',
        personality: '认真、可靠',
        scenario: '工作台',
        example_dialogue: ['你好', '早上好'],
      })
    );
    expect(result.ok).toBe(true);
    expect(result.name).toBe('小雨');
    expect(result.personalityFields?.description).toBe('温柔的助手');
    expect(result.personalityFields?.personality).toBe('认真、可靠');
    expect(result.personalityFields?.example_dialogue).toBe('["你好","早上好"]');
    expect(result).not.toHaveProperty('activeCardId');
    expect(result.personalityFields).not.toHaveProperty('activeCardId');
  });

  it('非法 JSON 返回失败原因，不产出卡标识', () => {
    const result = parseCardPreview('{not json');
    expect(result.ok).toBe(false);
    expect(result.reason).toBeTruthy();
    expect(result).not.toHaveProperty('activeCardId');
    expect(result.name).toBeUndefined();
  });

  it('空内容返回失败原因', () => {
    expect(parseCardPreview('').ok).toBe(false);
    expect(parseCardPreview('   ').ok).toBe(false);
  });

  it('缺少可识别卡字段的 JSON 返回失败', () => {
    const result = parseCardPreview('{"foo":"bar"}');
    expect(result.ok).toBe(false);
    expect(result.reason).toBeTruthy();
  });

  it('数组或标量根节点返回失败', () => {
    expect(parseCardPreview('[]').ok).toBe(false);
    expect(parseCardPreview('"文本"').ok).toBe(false);
    expect(parseCardPreview('null').ok).toBe(false);
  });

  it('卡原文夹带卡标识字段时摘要也不透传该字段', () => {
    const result = parseCardPreview(JSON.stringify({ name: '小雨', activeCardId: 'card_should_not_leak' }));
    expect(result.ok).toBe(true);
    expect(result).not.toHaveProperty('activeCardId');
    expect(result.personalityFields).not.toHaveProperty('activeCardId');
  });

  it('v2/v3 嵌套 data 卡可识别，摘要取自 data 且不含 spec 元数据', () => {
    const result = parseCardPreview(
      JSON.stringify({
        spec: 'chara_card_v3',
        spec_version: '3.0',
        data: {
          name: '小雨',
          description: '温柔的助手',
          personality: '认真',
          activeCardId: 'card_should_not_leak',
        },
      })
    );
    expect(result.ok).toBe(true);
    expect(result.name).toBe('小雨');
    expect(result.personalityFields?.description).toBe('温柔的助手');
    expect(result.personalityFields?.personality).toBe('认真');
    expect(result.personalityFields).not.toHaveProperty('spec');
    expect(result.personalityFields).not.toHaveProperty('spec_version');
    expect(result.personalityFields).not.toHaveProperty('activeCardId');
  });

  it('data 非对象时回退根节点', () => {
    const result = parseCardPreview(JSON.stringify({ data: 'not-object', name: '小雨', description: '温柔' }));
    expect(result.ok).toBe(true);
    expect(result.name).toBe('小雨');
    expect(result.personalityFields?.description).toBe('温柔');
  });
});
