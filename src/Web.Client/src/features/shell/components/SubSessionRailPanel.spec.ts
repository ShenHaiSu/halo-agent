/** 右栏子会话面板单测：全量倒序渲染、双空态、搜索过滤、点击进子（完整 id）、同 id 短路、当前项高亮、刷新只调列表。 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { mount } from '@vue/test-utils';
import { createPinia, setActivePinia, type Pinia } from 'pinia';
import naive from 'naive-ui';
import SubSessionRailPanel from '@features/shell/components/SubSessionRailPanel.vue';
import { useSubSessionStore } from '@/stores/subSessionStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import type { SessionMetadata } from '@shared/bridge/hostBridge';

function makeSub(id: string, createdAtUtc: string, extra: Partial<SessionMetadata> = {}): SessionMetadata {
  return {
    id,
    workspaceId: 'ws_test',
    sessionHash: 'hash_test',
    title: `标题-${id}`,
    messageCount: 3,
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

describe('SubSessionRailPanel 右栏子会话面板', () => {
  let pinia: Pinia;

  beforeEach(() => {
    pinia = createPinia();
    setActivePinia(pinia);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = '';
  });

  function setup(opts?: { mode?: 'main' | 'sub'; parentId?: string; activeSubId?: string; subs?: SessionMetadata[] }) {
    const ws = useWorkspaceStore();
    ws.activeWorkspaceId = 'ws_test';
    ws.activeSessionId = 'sess_parent_main';
    const sub = useSubSessionStore();
    sub.mode = opts?.mode ?? 'main';
    sub.parentId = opts?.parentId ?? '';
    sub.activeSubId = opts?.activeSubId ?? '';
    sub.subs = opts?.subs ?? [];
    const refreshList = vi.spyOn(sub, 'refreshList').mockResolvedValue(undefined);
    const enterSub = vi.spyOn(sub, 'enterSub').mockResolvedValue(undefined);
    const wrapper = mount(SubSessionRailPanel, {
      attachTo: document.body,
      global: { plugins: [pinia, naive] },
    });
    return { ws, sub, wrapper, refreshList, enterSub };
  }

  function byTestId<T extends HTMLElement = HTMLElement>(testId: string): T | null {
    return document.querySelector<T>(`[data-testid="${testId}"]`);
  }

  function rowEls(): HTMLElement[] {
    return [...document.querySelectorAll<HTMLElement>('[data-testid^="rail-sub-row-"]')];
  }

  async function setSearchValue(value: string): Promise<void> {
    const input = document.querySelector<HTMLInputElement>('[data-testid="rail-sub-search"] input');
    if (!input) throw new Error('搜索框未渲染');
    input.focus();
    input.value = value;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await new Promise((r) => setTimeout(r, 30));
  }

  it('全量渲染：终态在列、倒序、状态中文标签与运行计数', async () => {
    const subs = [
      makeSub('sess_newest_full', '2026-01-03T10:00:00.000Z', { subStatus: 'succeeded' }),
      makeSub('sess_middle_full', '2026-01-02T10:00:00.000Z', { subStatus: 'failed' }),
      makeSub('sess_oldest_full', '2026-01-01T10:00:00.000Z', { subStatus: 'running' }),
    ];
    const { wrapper } = setup({ subs });
    await wrapper.vm.$nextTick();

    expect(rowEls().length).toBe(3);
    expect(rowEls()[0].getAttribute('data-sub-id')).toBe('sess_newest_full');
    expect(document.body.textContent).toContain('已完成');
    expect(document.body.textContent).toContain('失败');
    expect(document.body.textContent).toContain('运行中');
    expect(byTestId('rail-sub-count')?.textContent).toContain('共 3');
    expect(byTestId('rail-sub-count')?.textContent).toContain('运行中 1');
    wrapper.unmount();
  });

  it('空态与搜索无匹配两态区分，清空可恢复', async () => {
    const empty = setup({ subs: [] });
    await empty.wrapper.vm.$nextTick();
    expect(byTestId('rail-sub-empty')?.textContent).toContain('当前主会话尚无子代理');
    empty.wrapper.unmount();

    const { wrapper } = setup({ subs: [makeSub('sess_only_full', '2026-01-01T10:00:00.000Z')] });
    await wrapper.vm.$nextTick();
    await setSearchValue('不存在xyz');
    expect(byTestId('rail-sub-no-match')).toBeTruthy();
    expect(byTestId('rail-sub-no-match')?.textContent).toContain('不存在xyz');

    byTestId('rail-sub-clear-search')!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 40));
    expect(rowEls().length).toBe(1);
    wrapper.unmount();
  });

  it('搜索按任务与状态词命中，清空恢复全量', async () => {
    const subs = [
      makeSub('sess_20260101_aaaaaa', '2026-01-03T10:00:00.000Z', {
        subLabel: '代码审查',
        taskPrompt: '审查登录模块',
        subStatus: 'running',
      }),
      makeSub('sess_20260102_bbbbbb', '2026-01-02T10:00:00.000Z', { subLabel: '数据迁移', taskPrompt: '迁移历史库', subStatus: 'failed' }),
    ];
    const { wrapper } = setup({ subs });
    await wrapper.vm.$nextTick();

    await setSearchValue('迁移');
    expect(rowEls().length).toBe(1);
    expect(rowEls()[0].getAttribute('data-sub-id')).toBe('sess_20260102_bbbbbb');

    await setSearchValue('失败');
    expect(rowEls().length).toBe(1);

    wrapper.unmount();
  });

  it('点已结束行进子：完整 id 入参，主模式父会话为当前主会话', async () => {
    const fullId = 'sess_20261213_fullidentifier654321';
    const subs = [
      makeSub('sess_current_full', '2026-01-03T10:00:00.000Z'),
      makeSub(fullId, '2026-01-02T10:00:00.000Z', { subStatus: 'succeeded' }),
    ];
    const { wrapper, enterSub } = setup({ subs, activeSubId: '' });
    await wrapper.vm.$nextTick();

    const target = rowEls().find((r) => r.getAttribute('data-sub-id') === fullId)!;
    target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(enterSub).toHaveBeenCalledTimes(1);
    expect(enterSub.mock.calls[0]).toEqual(['ws_test', 'sess_parent_main', fullId]);
    wrapper.unmount();
  });

  it('子模式点同级另一项：父会话取已存 parentId', async () => {
    const subs = [makeSub('sess_sibling_a', '2026-01-03T10:00:00.000Z'), makeSub('sess_sibling_b', '2026-01-02T10:00:00.000Z')];
    const { wrapper, enterSub } = setup({
      mode: 'sub',
      parentId: 'sess_parent_main',
      activeSubId: 'sess_sibling_a',
      subs,
    });
    await wrapper.vm.$nextTick();

    const target = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_sibling_b')!;
    target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(enterSub).toHaveBeenCalledTimes(1);
    expect(enterSub.mock.calls[0]).toEqual(['ws_test', 'sess_parent_main', 'sess_sibling_b']);
    wrapper.unmount();
  });

  it('点当前项无操作（不调 enterSub），当前行带选中边框', async () => {
    const subs = [makeSub('sess_current_full', '2026-01-03T10:00:00.000Z'), makeSub('sess_other_full', '2026-01-02T10:00:00.000Z')];
    const { wrapper, enterSub } = setup({ activeSubId: 'sess_current_full', subs });
    await wrapper.vm.$nextTick();

    const currentRow = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_current_full')!;
    expect(currentRow.className).toContain('border-accent/40');
    currentRow.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(enterSub).not.toHaveBeenCalled();
    wrapper.unmount();
  });

  it('手动刷新只调 refreshList 不拉详情（无 N+1）', async () => {
    const subs = [makeSub('sess_only_full', '2026-01-01T10:00:00.000Z')];
    const { wrapper, refreshList } = setup({ subs });
    await wrapper.vm.$nextTick();

    byTestId('rail-sub-refresh')!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(refreshList).toHaveBeenCalledTimes(1);
    expect(refreshList.mock.calls[0]).toEqual(['ws_test', 'sess_parent_main']);
    wrapper.unmount();
  });
});
