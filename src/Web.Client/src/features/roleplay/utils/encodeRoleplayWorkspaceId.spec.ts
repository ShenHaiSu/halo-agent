import { describe, expect, it } from 'vitest';
import { RP_SCOPE_PREFIX, encodeRoleplayWorkspaceId } from './encodeRoleplayWorkspaceId';

describe('roleplay 虚拟工作区 id 编码', () => {
  it('前缀常量锁定为 rp:', () => {
    expect(RP_SCOPE_PREFIX).toBe('rp:');
  });

  it('裸 rp_ 会话 id 编码为 rp: 前缀虚拟工作区 id', () => {
    expect(encodeRoleplayWorkspaceId('rp_1')).toBe('rp:rp_1');
    expect(encodeRoleplayWorkspaceId('rp_20260101123456_abc')).toBe('rp:rp_20260101123456_abc');
  });

  it('边界输入按纯拼接语义处理：空串得前缀本身，已带前缀则原样叠加', () => {
    expect(encodeRoleplayWorkspaceId('')).toBe('rp:');
    expect(encodeRoleplayWorkspaceId('rp:rp_1')).toBe('rp:rp:rp_1');
  });
});
