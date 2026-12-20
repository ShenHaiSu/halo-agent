import { describe, expect, it } from 'vitest';
import type { SpaceConfigDto } from '@shared/bridge/protocol/hostApi';
import type { HistoryBranchContext } from '@features/session/utils/historyAnchor';
import { spaceBranchPreviewFromConfig, spaceBranchSnapshotFromUnknown } from './spaceBranch';

const context: HistoryBranchContext = {
  sessionId: 'rp_source',
  anchorMessageId: 'msg-2',
  anchorText: '锚点',
  turnNumber: 2,
  setupComplete: true,
};

const config = (extra: Record<string, unknown> = {}): SpaceConfigDto =>
  ({
    sessionId: 'rp_source',
    setupComplete: true,
    cardLocked: true,
    activeCardId: 'card-1',
    cardMetadata: { displayName: '林小姐', tags: [] },
    worldbookOrder: [],
    stateJson: '{}',
    updatedAtUtc: '2026-01-02T00:00:00Z',
    ...extra,
  }) as SpaceConfigDto;

describe('锚点快照预览映射', () => {
  it('读取卡、锁态、世界书模型写入、事件和固化时点', () => {
    const preview = spaceBranchPreviewFromConfig(
      config({
        branchSnapshot: {
          cardDisplayName: '林小姐',
          card_locked: 1,
          worldbook: [{ source: 'user' }, { source: 'model' }, { originCallId: 'call-1' }],
          events: [{ seq: 1 }, { seq: 2 }],
          frozenAtUtc: '2026-01-02T03:04:05Z',
        },
      }),
      context
    );
    expect(preview.snapshot).toMatchObject({
      turnNumber: 2,
      cardName: '林小姐',
      cardLocked: true,
      worldbookCount: 3,
      modelWriteCount: 2,
      eventCount: 2,
      frozenAtUtc: '2026-01-02T03:04:05Z',
    });
    expect(preview.snapshotAvailable).toBe(true);
  });

  it('旧配置不伪造锚点快照，显式无快照才禁用', () => {
    expect(spaceBranchPreviewFromConfig(config(), context)).toMatchObject({ snapshot: null, snapshotAvailable: undefined });
    expect(spaceBranchPreviewFromConfig(config({ hasSnapshot: false }), context).snapshotAvailable).toBe(false);
  });

  it('分支配置 provenance 被清空时保留源已删展示态', () => {
    const preview = spaceBranchPreviewFromConfig(
      config({
        branchSourceJson: null,
        branchAnchorSnapshotId: null,
        title: '原故事:branch:rp_old',
      }),
      context
    );
    expect(preview.provenance).toMatchObject({ sourceDeleted: true, sourceSessionId: null });
  });

  it('快照 JSON 字符串可读取且不混入当前 stateJson', () => {
    const snapshot = spaceBranchSnapshotFromUnknown(
      JSON.stringify({
        cardName: '卡',
        cardLocked: false,
        worldbookCount: 1,
        modelWriteCount: 1,
        eventCount: 0,
        frozenAtUtc: 'now',
      }),
      8
    );
    expect(snapshot).toMatchObject({ turnNumber: 8, cardName: '卡', worldbookCount: 1, modelWriteCount: 1 });
  });
});
