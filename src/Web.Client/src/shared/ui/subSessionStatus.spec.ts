/** 子会话状态元信息与倒序/过滤纯函数单测：口径与顶栏胶囊及后端列表排序一致。 */
import { describe, expect, it } from 'vitest';
import type { SessionMetadata } from '@shared/bridge/hostBridge';
import {
  compareSubSessionsNewestFirst,
  filterSubSessions,
  getSubSessionShortId,
  getSubSessionStatusMeta,
  normalizeSubSessionStatus,
  sortSubSessionsNewestFirst,
} from '@shared/ui/subSessionStatus';

function makeSub(id: string, createdAtUtc: string, extra: Partial<SessionMetadata> = {}): SessionMetadata {
  return {
    id,
    workspaceId: 'ws_test',
    sessionHash: 'hash_test',
    title: `标题-${id}`,
    messageCount: 1,
    totalInputTokens: 0,
    totalOutputTokens: 0,
    totalCachedTokens: 0,
    isPinned: false,
    createdAtUtc,
    updatedAtUtc: createdAtUtc,
    subLabel: `标签-${id}`,
    subStatus: 'succeeded',
    taskPrompt: `任务-${id}`,
    ...extra,
  };
}

describe('normalizeSubSessionStatus 状态归一化', () => {
  it('大写与空白统一小写去空白', () => {
    expect(normalizeSubSessionStatus(' Running ')).toBe('running');
    expect(normalizeSubSessionStatus('FAILED')).toBe('failed');
  });

  it('空串与非字符串收敛为空串', () => {
    expect(normalizeSubSessionStatus('')).toBe('');
    expect(normalizeSubSessionStatus('   ')).toBe('');
    expect(normalizeSubSessionStatus(null)).toBe('');
    expect(normalizeSubSessionStatus(undefined)).toBe('');
    expect(normalizeSubSessionStatus(123)).toBe('');
  });
});

describe('getSubSessionStatusMeta 七态元信息', () => {
  it('running 映射运行中与 info', () => {
    const meta = getSubSessionStatusMeta('running');
    expect(meta.label).toBe('运行中');
    expect(meta.capsuleLabel).toBe('子会话运行中');
    expect(meta.tagType).toBe('info');
    expect(meta.dotClass).toBeTruthy();
  });

  it('pending 与 truncated 映射排队/截断与 warning', () => {
    expect(getSubSessionStatusMeta('pending').label).toBe('排队中');
    expect(getSubSessionStatusMeta('pending').capsuleLabel).toBe('子会话排队中');
    expect(getSubSessionStatusMeta('pending').tagType).toBe('warning');
    expect(getSubSessionStatusMeta('truncated').label).toBe('截断停止');
    expect(getSubSessionStatusMeta('truncated').capsuleLabel).toBe('子会话截断停止');
    expect(getSubSessionStatusMeta('truncated').tagType).toBe('warning');
  });

  it('succeeded 映射已完成与 success', () => {
    const meta = getSubSessionStatusMeta('succeeded');
    expect(meta.label).toBe('已完成');
    expect(meta.capsuleLabel).toBe('子会话已完成');
    expect(meta.tagType).toBe('success');
  });

  it('failed 映射失败与 error，cancelled 映射已取消与 default', () => {
    expect(getSubSessionStatusMeta('failed').label).toBe('失败');
    expect(getSubSessionStatusMeta('failed').capsuleLabel).toBe('子会话失败');
    expect(getSubSessionStatusMeta('failed').tagType).toBe('error');
    expect(getSubSessionStatusMeta('cancelled').label).toBe('已取消');
    expect(getSubSessionStatusMeta('cancelled').capsuleLabel).toBe('子会话已取消');
    expect(getSubSessionStatusMeta('cancelled').tagType).toBe('default');
  });

  it('未知与空值走兜底文案与 default', () => {
    for (const raw of ['', 'unknown', 'something-else', null, undefined]) {
      const meta = getSubSessionStatusMeta(raw);
      expect(meta.label).toBe('子会话');
      expect(meta.capsuleLabel).toBe('子会话');
      expect(meta.tagType).toBe('default');
    }
  });

  it('归一化后仍可命中（大小写混写）', () => {
    expect(getSubSessionStatusMeta(' RuNnInG ').label).toBe('运行中');
  });
});

describe('compareSubSessionsNewestFirst 与 sortSubSessionsNewestFirst 倒序口径', () => {
  it('混合创建时间严格倒序，最新第一', () => {
    const subs = [
      makeSub('sess_old', '2026-01-01T10:00:00.000Z'),
      makeSub('sess_new', '2026-01-03T10:00:00.000Z'),
      makeSub('sess_mid', '2026-01-02T10:00:00.000Z'),
    ];
    expect(sortSubSessionsNewestFirst(subs).map((s) => s.id)).toEqual(['sess_new', 'sess_mid', 'sess_old']);
  });

  it('同刻并列按完整 id 降序且重复调用结果一致', () => {
    const t = '2026-02-01T12:00:00.000Z';
    const subs = [makeSub('sess_a', t), makeSub('sess_c', t), makeSub('sess_b', t)];
    const first = sortSubSessionsNewestFirst(subs).map((s) => s.id);
    const second = sortSubSessionsNewestFirst(subs).map((s) => s.id);
    expect(first).toEqual(['sess_c', 'sess_b', 'sess_a']);
    expect(second).toEqual(first);
    expect(compareSubSessionsNewestFirst(subs[1], subs[0])).toBeLessThan(0);
    expect(compareSubSessionsNewestFirst(subs[0], subs[1])).toBeGreaterThan(0);
    expect(compareSubSessionsNewestFirst(subs[0], subs[0])).toBe(0);
  });

  it('坏时间（空/零值年/非法/年<2000）全部垫底，组内正常时间倒序兜底、等值按 id 降序', () => {
    const subs = [
      makeSub('sess_bad_empty', ''),
      makeSub('sess_ok_new', '2026-03-02T09:00:00.000Z'),
      makeSub('sess_bad_invalid', 'not-a-date'),
      makeSub('sess_ok_old', '2026-03-01T09:00:00.000Z'),
      makeSub('sess_bad_zero_b', '0001-01-01T00:00:00.000Z'),
      makeSub('sess_bad_zero_a', '0001-01-01T00:00:00.000Z'),
      makeSub('sess_bad_old', '1999-12-31T23:59:59.000Z'),
    ];
    const sorted = sortSubSessionsNewestFirst(subs).map((s) => s.id);
    expect(sorted.slice(0, 2)).toEqual(['sess_ok_new', 'sess_ok_old']);
    // 坏时间组统一按 id 降序（不比坏时间本身）：零值年一对 b 在 a 前，1999 项居中，空/非法项按 id 落在后段。
    expect(sorted).not.toContain('2026');
    expect(sorted.indexOf('sess_bad_zero_b')).toBeLessThan(sorted.indexOf('sess_bad_zero_a'));
    expect(sorted.indexOf('sess_bad_old')).toBeLessThan(sorted.indexOf('sess_bad_zero_a'));
    for (const badId of ['sess_bad_empty', 'sess_bad_invalid', 'sess_bad_zero_a', 'sess_bad_zero_b', 'sess_bad_old']) {
      expect(sorted.indexOf(badId)).toBeGreaterThanOrEqual(2);
    }
    expect(new Set(sorted).size).toBe(subs.length);
  });

  it('排序函数不原地改入参数组', () => {
    const subs = [makeSub('sess_old', '2026-01-01T10:00:00.000Z'), makeSub('sess_new', '2026-01-03T10:00:00.000Z')];
    const before = subs.map((s) => s.id);
    sortSubSessionsNewestFirst(subs);
    expect(subs.map((s) => s.id)).toEqual(before);
  });
});

describe('filterSubSessions 搜索过滤', () => {
  const subs = [
    makeSub('sess_20260101_aaaaaa', '2026-01-03T10:00:00.000Z', {
      subLabel: '代码审查',
      subStatus: 'running',
      taskPrompt: '审查登录模块',
      title: '审查标题',
    }),
    makeSub('sess_20260102_bbbbbb', '2026-01-02T10:00:00.000Z', {
      subLabel: '数据迁移',
      subStatus: 'failed',
      taskPrompt: '迁移历史库',
      title: '迁移标题',
    }),
    makeSub('sess_20260103_cccccc', '2026-01-01T10:00:00.000Z', {
      subLabel: '文档整理',
      subStatus: 'succeeded',
      taskPrompt: '整理说明文档',
      title: '文档标题',
    }),
  ];

  it('按标签子串命中且保持相对序', () => {
    expect(filterSubSessions(subs, '审查').map((s) => s.id)).toEqual(['sess_20260101_aaaaaa']);
  });

  it('按任务子串命中', () => {
    expect(filterSubSessions(subs, '迁移历史').map((s) => s.id)).toEqual(['sess_20260102_bbbbbb']);
  });

  it('按完整 id 命中（大小写不敏感）', () => {
    expect(filterSubSessions(subs, 'SESS_20260102_BBBBBB').map((s) => s.id)).toEqual(['sess_20260102_bbbbbb']);
  });

  it('按短 id（后 6 位）命中', () => {
    expect(getSubSessionShortId('sess_20260103_cccccc')).toBe('cccccc');
    expect(filterSubSessions(subs, 'CCCCCC').map((s) => s.id)).toEqual(['sess_20260103_cccccc']);
  });

  it('按状态中文标签与状态原文命中', () => {
    expect(filterSubSessions(subs, '运行中').map((s) => s.id)).toEqual(['sess_20260101_aaaaaa']);
    expect(filterSubSessions(subs, '失败').map((s) => s.id)).toEqual(['sess_20260102_bbbbbb']);
    expect(filterSubSessions(subs, 'running').map((s) => s.id)).toEqual(['sess_20260101_aaaaaa']);
    expect(filterSubSessions(subs, 'FAILED').map((s) => s.id)).toEqual(['sess_20260102_bbbbbb']);
  });

  it('按标题命中', () => {
    expect(filterSubSessions(subs, '文档标题').map((s) => s.id)).toEqual(['sess_20260103_cccccc']);
  });

  it('空关键词原样返回（同序同长、新数组）', () => {
    const out = filterSubSessions(subs, '   ');
    expect(out.map((s) => s.id)).toEqual(subs.map((s) => s.id));
    expect(out).not.toBe(subs);
  });

  it('无命中返回空数组', () => {
    expect(filterSubSessions(subs, '不存在的关键词xyz')).toEqual([]);
  });

  it('过滤不改入参数组引用与内容', () => {
    const copy = [...subs];
    filterSubSessions(subs, '审查');
    expect(subs).toEqual(copy);
    expect(subs.map((s) => s.id)).toEqual(copy.map((s) => s.id));
  });
});
