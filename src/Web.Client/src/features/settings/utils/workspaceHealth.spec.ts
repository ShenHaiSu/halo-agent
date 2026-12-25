import { describe, expect, it } from 'vitest';
import type { OrphanWorkspaceHistoryItem } from '@shared/bridge/hostBridge';
import {
  ORPHAN_ID_PATTERN,
  describeOrphanDeleteConfirm,
  diffOrphanHistory,
  filterAlertableOrphans,
  isSnoozed,
  remainingSnoozeDays,
  snoozeUntilMs,
} from './workspaceHealth';

const NOW = Date.parse('2026-12-25T00:00:00.000Z');

function makeItem(workspaceId: string, overrides: Partial<OrphanWorkspaceHistoryItem> = {}): OrphanWorkspaceHistoryItem {
  return {
    workspaceId,
    databasePath: `D:\\Data\\sessions\\${workspaceId}\\history.db`,
    sizeBytes: 2048,
    detectedAtUtc: '2026-12-25T00:00:00.000Z',
    consecutiveFailureCount: 0,
    forceAlert: false,
    ...overrides,
  };
}

describe('孤儿历史库纯函数', () => {
  it('ID 形态只认 ws_ 加 10 位十六进制（大小写不敏感）', () => {
    expect(ORPHAN_ID_PATTERN.test('ws_0123456789')).toBe(true);
    expect(ORPHAN_ID_PATTERN.test('WS_ABCDEF0123')).toBe(true);
    expect(ORPHAN_ID_PATTERN.test('ws_012345678')).toBe(false);
    expect(ORPHAN_ID_PATTERN.test('ws_01234567890')).toBe(false);
    expect(ORPHAN_ID_PATTERN.test('ws_mock')).toBe(false);
    expect(ORPHAN_ID_PATTERN.test('ws_012345678g')).toBe(false);
  });

  it('差集按 OrdinalIgnoreCase 排除已登记项，过滤空/坏 id，去重升序', () => {
    const result = diffOrphanHistory(
      ['ws_bbbbbbbbbb', 'WS_AAAAAAAAAA', 'ws_aaaaaaaaaa', 'ws_mock', '', '  ', 'ws_cccccccccc', null as unknown as string],
      ['WS_CCCCCCCCCC', 'ws_dddddddddd']
    );
    expect(result).toEqual(['ws_aaaaaaaaaa', 'ws_bbbbbbbbbb']);
  });

  it('静默到期边界 now === untilMs 视为已到期，大小写不敏感匹配键', () => {
    const snoozes = { ws_aaaaaaaaaa: { untilMs: NOW + 1000, days: 1 } };
    expect(isSnoozed('WS_AAAAAAAAAA', NOW, snoozes)).toBe(true);
    expect(isSnoozed('ws_aaaaaaaaaa', NOW + 999, snoozes)).toBe(true);
    expect(isSnoozed('ws_aaaaaaaaaa', NOW + 1000, snoozes)).toBe(false);
    expect(isSnoozed('ws_bbbbbbbbbb', NOW, snoozes)).toBe(false);
    expect(isSnoozed('', NOW, snoozes)).toBe(false);
  });

  it('1 / 7 / 30 天静默计算，非法天数不产生静默', () => {
    expect(snoozeUntilMs(NOW, 1)).toBe(NOW + 86_400_000);
    expect(snoozeUntilMs(NOW, 7)).toBe(NOW + 7 * 86_400_000);
    expect(snoozeUntilMs(NOW, 30)).toBe(NOW + 30 * 86_400_000);
    expect(snoozeUntilMs(NOW, 0)).toBe(NOW);
    expect(snoozeUntilMs(NOW, 14)).toBe(NOW);
    expect(isSnoozed('ws_aaaaaaaaaa', NOW + 1000, { ws_aaaaaaaaaa: { untilMs: snoozeUntilMs(NOW, 0), days: 0 } })).toBe(false);
  });

  it('剩余天数向上取整且不小于 0', () => {
    expect(remainingSnoozeDays(NOW + 86_400_000, NOW)).toBe(1);
    expect(remainingSnoozeDays(NOW + 86_400_000 + 1, NOW)).toBe(2);
    expect(remainingSnoozeDays(NOW - 5000, NOW)).toBe(0);
    expect(remainingSnoozeDays(Number.NaN, NOW)).toBe(0);
  });

  it('forceAlert 覆盖静默，普通静默项不计入角标但仍留在完整清单', () => {
    const items = [
      makeItem('ws_aaaaaaaaaa'),
      makeItem('ws_bbbbbbbbbb', { forceAlert: true, consecutiveFailureCount: 3 }),
      makeItem('ws_cccccccccc'),
    ];
    const snoozes = {
      ws_aaaaaaaaaa: { untilMs: NOW + 86_400_000, days: 1 },
      ws_bbbbbbbbbb: { untilMs: NOW + 86_400_000, days: 1 },
    };
    expect(filterAlertableOrphans(items, NOW, snoozes).map((i) => i.workspaceId)).toEqual(['ws_bbbbbbbbbb', 'ws_cccccccccc']);
    expect(items).toHaveLength(3);
  });

  it('删除确认文案包含 ID 与复制入口、路径、格式化大小、来源、精确范围与不可恢复不做备份', () => {
    const text = describeOrphanDeleteConfirm(
      makeItem('ws_0123456789', { databasePath: 'D:\\Data\\sessions\\ws_0123456789\\history.db', sizeBytes: 2 * 1024 * 1024 })
    );
    expect(text).toContain('ws_0123456789');
    expect(text).toContain('复制 ID');
    expect(text).toContain('D:\\Data\\sessions\\ws_0123456789\\history.db');
    expect(text).toContain('2.0 MB');
    expect(text).toContain('索引中无此工作区，疑似已解绑/残留');
    expect(text).toContain('精确删除范围：仅删除该目录下 history.db / 备份 / WAL / SHM 与会话附件');
    expect(text).toContain('不触碰工作区索引与项目源码文件');
    expect(text).toContain('删除后不可恢复，本操作不做备份');
  });
});
