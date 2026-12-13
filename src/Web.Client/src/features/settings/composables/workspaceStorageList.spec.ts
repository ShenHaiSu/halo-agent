import { describe, expect, it } from 'vitest';
import type { WorkspaceDatabaseStorageDetail, WorkspaceInfo } from '@shared/bridge/hostBridge';
import {
  TOP_WORKSPACE_COUNT,
  buildWorkspaceDisplayNameMap,
  displayNameOf,
  filterWorkspaceStorage,
  occupancyBytes,
  selectVisibleWorkspaceStorage,
  sortWorkspaceStorageByOccupancy,
} from './workspaceStorageList';

function makeDetail(partial: Partial<WorkspaceDatabaseStorageDetail> & { workspaceId: string }): WorkspaceDatabaseStorageDetail {
  return {
    databasePath: `D:\\HaloAgentData\\sessions\\${partial.workspaceId}\\history.db`,
    physicalBytes: 0,
    pageSizeBytes: 0,
    pageCount: 0,
    freePageCount: 0,
    usedPageBytes: 0,
    reclaimablePageBytes: 0,
    backupBytes: 0,
    walBytes: 0,
    shmBytes: 0,
    tempBytes: 0,
    measured: true,
    warning: null,
    measuredAtUtc: '2026-12-13T00:00:00Z',
    ...partial,
  };
}

function makeWorkspace(partial: Partial<WorkspaceInfo> & { id: string }): WorkspaceInfo {
  return {
    name: partial.id,
    alias: null,
    displayName: undefined,
    rootPath: `D:\\HaloAgentData\\sessions\\${partial.id}`,
    workspaceHash: partial.id,
    defaultProviderId: null,
    defaultModelId: null,
    isPinned: false,
    createdAtUtc: '2026-12-13T00:00:00Z',
    lastOpenedAtUtc: '2026-12-13T00:00:00Z',
    directoryExists: true,
    ...partial,
  };
}

function fiveWorkspaces(): WorkspaceDatabaseStorageDetail[] {
  return [
    makeDetail({ workspaceId: 'ws_a', physicalBytes: 100 }),
    makeDetail({ workspaceId: 'ws_b', physicalBytes: 500 }),
    makeDetail({ workspaceId: 'ws_c', physicalBytes: 300 }),
    makeDetail({ workspaceId: 'ws_d', physicalBytes: 400 }),
    makeDetail({ workspaceId: 'ws_e', physicalBytes: 200 }),
  ];
}

describe('工作区存储列表展示逻辑', () => {
  it('占用计算汇总物理/备份/WAL/SHM，忽略 temp 并把非法值按 0 处理', () => {
    expect(
      occupancyBytes(
        makeDetail({ workspaceId: 'ws_sum', physicalBytes: 1000, backupBytes: 200, walBytes: 30, shmBytes: 7, tempBytes: 99999 })
      )
    ).toBe(1237);
    expect(
      occupancyBytes(makeDetail({ workspaceId: 'ws_bad', physicalBytes: -5, backupBytes: Number.NaN, walBytes: 10, shmBytes: 0 }))
    ).toBe(10);
  });

  it('排序按占用降序，未测量行沉底即使其备份数值更大', () => {
    const input = [
      makeDetail({ workspaceId: 'ws_unmeasured', measured: false, backupBytes: 9999 }),
      makeDetail({ workspaceId: 'ws_small', physicalBytes: 100 }),
      makeDetail({ workspaceId: 'ws_big', physicalBytes: 500 }),
    ];
    expect(sortWorkspaceStorageByOccupancy(input).map((d) => d.workspaceId)).toEqual(['ws_big', 'ws_small', 'ws_unmeasured']);
  });

  it('占用相同按 workspaceId 升序，且不改动入参顺序', () => {
    const input = [makeDetail({ workspaceId: 'ws_b', physicalBytes: 100 }), makeDetail({ workspaceId: 'ws_a', physicalBytes: 100 })];
    const before = input.map((d) => d.workspaceId);
    const result = sortWorkspaceStorageByOccupancy(input);
    expect(result.map((d) => d.workspaceId)).toEqual(['ws_a', 'ws_b']);
    expect(result).not.toBe(input);
    expect(input.map((d) => d.workspaceId)).toEqual(before);
  });

  it('名称映射按 displayName → alias → name → id 逐级回退，未命中回退 id', () => {
    const map = buildWorkspaceDisplayNameMap([
      makeWorkspace({ id: 'ws_1', name: 'Raw One', alias: 'Alias One', displayName: 'Shown One' }),
      makeWorkspace({ id: 'ws_2', name: 'Raw Two', alias: 'Alias Two', displayName: '' }),
      makeWorkspace({ id: 'ws_3', name: 'Raw Three', alias: null, displayName: '' }),
      makeWorkspace({ id: 'ws_4', name: '', alias: null, displayName: '' }),
    ]);
    expect(displayNameOf('ws_1', map)).toBe('Shown One');
    expect(displayNameOf('ws_2', map)).toBe('Alias Two');
    expect(displayNameOf('ws_3', map)).toBe('Raw Three');
    expect(displayNameOf('ws_4', map)).toBe('ws_4');
    expect(displayNameOf('ws_missing', map)).toBe('ws_missing');
    expect(displayNameOf('ws_1', new Map())).toBe('ws_1');
  });

  it('搜索按名称或 ID 子串命中、大小写不敏感，只删项不改相对序，空 query 返回同内容', () => {
    const nameMap = buildWorkspaceDisplayNameMap([
      makeWorkspace({ id: 'ws_alpha', name: 'Alpha Workspace' }),
      makeWorkspace({ id: 'ws_beta', name: 'Beta Workspace' }),
    ]);
    const input = [
      makeDetail({ workspaceId: 'ws_alpha' }),
      makeDetail({ workspaceId: 'ws_beta' }),
      makeDetail({ workspaceId: 'ws_gamma' }),
    ];
    expect(filterWorkspaceStorage(input, 'ALPHA', nameMap).map((d) => d.workspaceId)).toEqual(['ws_alpha']);
    expect(filterWorkspaceStorage(input, 'workspace', nameMap).map((d) => d.workspaceId)).toEqual(['ws_alpha', 'ws_beta']);
    expect(filterWorkspaceStorage(input, 'ws_', nameMap).map((d) => d.workspaceId)).toEqual(['ws_alpha', 'ws_beta', 'ws_gamma']);
    expect(filterWorkspaceStorage(input, '  ', nameMap).map((d) => d.workspaceId)).toEqual(['ws_alpha', 'ws_beta', 'ws_gamma']);
    expect(filterWorkspaceStorage(input, '', nameMap)).not.toBe(input);
    expect(filterWorkspaceStorage(input, 'nope', nameMap)).toEqual([]);
  });

  it('默认裁剪只返回占用前 3 名且顺序与排序一致', () => {
    const sorted = sortWorkspaceStorageByOccupancy(fiveWorkspaces());
    const visible = selectVisibleWorkspaceStorage(sorted, '', new Map(), false);
    expect(visible.map((d) => d.workspaceId)).toEqual(['ws_b', 'ws_d', 'ws_c']);
    expect(visible).toHaveLength(TOP_WORKSPACE_COUNT);
  });

  it('展开后返回全部工作区', () => {
    const sorted = sortWorkspaceStorageByOccupancy(fiveWorkspaces());
    expect(selectVisibleWorkspaceStorage(sorted, '', new Map(), true)).toHaveLength(5);
  });

  it('有搜索词时忽略 Top 3 展示全部命中，无命中返回空数组', () => {
    const nameMap = buildWorkspaceDisplayNameMap([
      makeWorkspace({ id: 'ws_a', name: 'Alpha' }),
      makeWorkspace({ id: 'ws_b', name: 'Beta' }),
      makeWorkspace({ id: 'ws_c', name: 'Gamma' }),
      makeWorkspace({ id: 'ws_d', name: 'Delta' }),
      makeWorkspace({ id: 'ws_e', name: 'Epsilon' }),
    ]);
    const sorted = sortWorkspaceStorageByOccupancy(fiveWorkspaces());
    expect(selectVisibleWorkspaceStorage(sorted, 'a', nameMap, false).map((d) => d.workspaceId)).toEqual(['ws_b', 'ws_d', 'ws_c', 'ws_a']);
    expect(selectVisibleWorkspaceStorage(sorted, 'ws_', nameMap, false)).toHaveLength(5);
    expect(selectVisibleWorkspaceStorage(sorted, 'nope', nameMap, false)).toEqual([]);
  });

  it('工作区数不超过 3 时默认全展示；未测量行沉底后被截掉，不占前 3 名额', () => {
    const three = fiveWorkspaces().slice(0, 3);
    expect(selectVisibleWorkspaceStorage(sortWorkspaceStorageByOccupancy(three), '', new Map(), false)).toHaveLength(3);
    const withUnmeasured = [
      makeDetail({ workspaceId: 'ws_m1', physicalBytes: 100 }),
      makeDetail({ workspaceId: 'ws_m2', physicalBytes: 200 }),
      makeDetail({ workspaceId: 'ws_m3', physicalBytes: 300 }),
      makeDetail({ workspaceId: 'ws_u1', measured: false, backupBytes: 999999 }),
      makeDetail({ workspaceId: 'ws_u2', measured: false, walBytes: 888888 }),
    ];
    expect(
      selectVisibleWorkspaceStorage(sortWorkspaceStorageByOccupancy(withUnmeasured), '', new Map(), false).map((d) => d.workspaceId)
    ).toEqual(['ws_m3', 'ws_m2', 'ws_m1']);
  });
});
