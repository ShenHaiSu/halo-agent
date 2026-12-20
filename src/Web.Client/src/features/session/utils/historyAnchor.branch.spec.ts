import { describe, expect, it } from 'vitest';
import {
  branchDisplayTitle,
  branchMarkerLabel,
  branchProvenanceText,
  parseHistoryBranchProvenance,
  type HistoryBranchProvenance,
} from './historyAnchor';

const fallback: HistoryBranchProvenance = {
  sourceSessionId: 'rp_source',
  sourceSessionTitle: '源会话',
  sourceDeleted: false,
  anchorSnapshotId: 'snap-anchor',
  branchDepth: 1,
};

describe('历史分支 provenance', () => {
  it('兼容下划线字段并保留分支深度', () => {
    const value = parseHistoryBranchProvenance({
      source_session_id: 'rp_source',
      source_session_title: '源会话',
      anchor_snapshot_id: 'snap-anchor',
      anchor_turn_number: 6,
      branch_depth: 2,
    });
    expect(value).toMatchObject({
      sourceSessionId: 'rp_source',
      sourceSessionTitle: '源会话',
      anchorSnapshotId: 'snap-anchor',
      anchorTurnNumber: 6,
      branchDepth: 2,
      sourceDeleted: false,
    });
  });

  it('显式空源转换为源已删，不生成墓碑会话', () => {
    const value = parseHistoryBranchProvenance(null, fallback);
    expect(value).toMatchObject({ sourceSessionId: null, sourceSessionTitle: null, sourceDeleted: true });
    expect(branchProvenanceText(value)).toContain('源已删');
  });

  it('分支的分支 marker 叠加而不是覆盖', () => {
    expect(branchMarkerLabel(2)).toBe(':branch::branch:');
    expect(branchDisplayTitle('新故事', { ...fallback, branchDepth: 2 })).toBe('新故事 :branch::branch:');
    expect(branchDisplayTitle('新故事 :branch:', { ...fallback, branchDepth: 2 })).toBe('新故事 :branch: :branch:');
  });

  it('读取宿主 title/marker 并还原来源名称', () => {
    const value = parseHistoryBranchProvenance({
      sourceSessionId: 'rp_source',
      title: '原故事:branch:rp_new',
      marker: ':branch:rp_new',
      frozenAtUtc: '2026-01-02T00:00:00Z',
      snapshotCount: 4,
    });
    expect(value).toMatchObject({
      sourceSessionTitle: '原故事',
      marker: ':branch:rp_new',
      frozenAtUtc: '2026-01-02T00:00:00Z',
      snapshotCount: 4,
      branchDepth: 1,
    });
  });
});
