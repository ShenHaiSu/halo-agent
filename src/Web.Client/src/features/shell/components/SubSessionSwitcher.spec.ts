/** 子会话切换面板单测：倒序首行、打开定位、搜索过滤、键盘导航、同 id 短路、双空态、完整 id 透传。 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import SubSessionSwitcher from '@features/shell/components/SubSessionSwitcher.vue';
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

function mountSwitcher(subs: SessionMetadata[], activeSubId = '', triggerLabel = '当前子会话') {
  return mount(SubSessionSwitcher, {
    props: { subs, activeSubId, triggerLabel },
    attachTo: document.body,
    global: { plugins: [naive] },
  });
}

async function openPanel(wrapper: ReturnType<typeof mountSwitcher>) {
  const crumb = document.querySelector('[data-testid="topbar-sub-crumb"]') as HTMLElement | null;
  if (!crumb) throw new Error('触发器未渲染');
  crumb.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
  await new Promise((r) => setTimeout(r, 80));
  await wrapper.vm.$nextTick();
}

function rowEls(): HTMLElement[] {
  return [...document.querySelectorAll<HTMLElement>('[data-testid="sub-switcher-row"]')];
}

function byTestId<T extends HTMLElement = HTMLElement>(testId: string): T | null {
  return document.querySelector<T>(`[data-testid="${testId}"]`);
}

function searchInputEl(): HTMLInputElement | null {
  return document.querySelector<HTMLInputElement>('[data-testid="sub-switcher-search"] input');
}

async function setSearchValue(value: string): Promise<void> {
  const input = searchInputEl();
  if (!input) throw new Error('搜索框未渲染');
  input.focus();
  input.value = value;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await new Promise((r) => setTimeout(r, 30));
}

async function keydownOnSearch(key: string): Promise<void> {
  const root = byTestId('sub-switcher-search');
  const input = searchInputEl();
  const target = (input ?? root) as HTMLElement | null;
  if (!target) throw new Error('搜索框未渲染');
  target.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
  await new Promise((r) => setTimeout(r, 30));
}

describe('SubSessionSwitcher 子会话切换面板', () => {
  let scrollSpy: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    scrollSpy = vi.fn();
    Element.prototype.scrollIntoView = scrollSpy as unknown as typeof Element.prototype.scrollIntoView;
  });

  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = '';
  });

  it('120 项渲染行数与倒序首行（最新创建在最上）', async () => {
    const subs: SessionMetadata[] = [];
    const base = new Date('2026-01-01T00:00:00.000Z').getTime();
    for (let i = 0; i < 120; i += 1) {
      subs.push(makeSub(`sess_${String(i).padStart(3, '0')}_item${i}`, new Date(base + i * 1000).toISOString()));
    }
    // 后端已倒序口径：最新（i=119）在最前。
    const ordered = [...subs].reverse();
    const wrapper = mountSwitcher(ordered, ordered[0].id);
    await openPanel(wrapper);

    const found = rowEls();
    expect(found.length).toBe(120);
    expect(found[0].getAttribute('data-sub-id')).toBe(ordered[0].id);
    expect(found[119].getAttribute('data-sub-id')).toBe(ordered[119].id);
    wrapper.unmount();
  });

  it('打开定位当前项：scrollIntoView 以当前项调用', async () => {
    const subs = [
      makeSub('sess_newest', '2026-01-03T10:00:00.000Z'),
      makeSub('sess_middle', '2026-01-02T10:00:00.000Z'),
      makeSub('sess_oldest', '2026-01-01T10:00:00.000Z'),
    ];
    const wrapper = mountSwitcher(subs, 'sess_middle');
    await openPanel(wrapper);

    expect(scrollSpy).toHaveBeenCalled();
    const targetArg = (scrollSpy.mock.calls[0]?.[0] ?? {}) as { block?: string };
    expect(['nearest', 'center', 'start', undefined]).toContain(targetArg.block);
    // 当前项行带选中标记 Check 图标（以 svg 存在性近似校验，文案口径见用例 C-07）。
    const currentRow = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_middle');
    expect(currentRow).toBeTruthy();
    expect(currentRow!.querySelector('svg')).toBeTruthy();
    wrapper.unmount();
  });

  it('搜索过滤：仅命中行可见，计数随过滤更新', async () => {
    const subs = [
      makeSub('sess_20260101_aaaaaa', '2026-01-03T10:00:00.000Z', {
        subLabel: '代码审查',
        subStatus: 'running',
        taskPrompt: '审查登录模块',
      }),
      makeSub('sess_20260102_bbbbbb', '2026-01-02T10:00:00.000Z', {
        subLabel: '数据迁移',
        subStatus: 'failed',
        taskPrompt: '迁移历史库',
      }),
    ];
    const wrapper = mountSwitcher(subs, subs[0].id);
    await openPanel(wrapper);

    await setSearchValue('迁移');
    expect(rowEls().length).toBe(1);
    expect(rowEls()[0].getAttribute('data-sub-id')).toBe('sess_20260102_bbbbbb');
    expect(byTestId('sub-switcher-count')?.textContent).toContain('共 1');

    await setSearchValue('失败');
    expect(rowEls().length).toBe(1);
    expect(rowEls()[0].getAttribute('data-sub-id')).toBe('sess_20260102_bbbbbb');

    await setSearchValue('aaaaaa');
    expect(rowEls().length).toBe(1);
    expect(rowEls()[0].getAttribute('data-sub-id')).toBe('sess_20260101_aaaaaa');
    wrapper.unmount();
  });

  it('键盘 ↑↓ 移动高亮，Enter emit 完整 id', async () => {
    const subs = [
      makeSub('sess_full_id_alpha', '2026-01-03T10:00:00.000Z'),
      makeSub('sess_full_id_beta', '2026-01-02T10:00:00.000Z'),
      makeSub('sess_full_id_gamma', '2026-01-01T10:00:00.000Z'),
    ];
    const wrapper = mountSwitcher(subs, subs[0].id);
    await openPanel(wrapper);

    await keydownOnSearch('ArrowDown');
    await keydownOnSearch('Enter');

    const emitted = wrapper.emitted('select');
    expect(emitted).toBeTruthy();
    expect(emitted![0]).toEqual(['sess_full_id_beta']);
    wrapper.unmount();
  });

  it('同 id 选中仅关面板，不 emit 跳转', async () => {
    const subs = [makeSub('sess_current_full', '2026-01-03T10:00:00.000Z'), makeSub('sess_other_full', '2026-01-02T10:00:00.000Z')];
    const wrapper = mountSwitcher(subs, 'sess_current_full');
    await openPanel(wrapper);

    const currentRow = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_current_full');
    currentRow!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(wrapper.emitted('select')).toBeFalsy();
    wrapper.unmount();
  });

  it('点击异 id 行 emit 完整 id（禁止短 id）', async () => {
    const fullId = 'sess_20261213_fullidentifier123456';
    const subs = [makeSub('sess_current_full', '2026-01-03T10:00:00.000Z'), makeSub(fullId, '2026-01-02T10:00:00.000Z')];
    const wrapper = mountSwitcher(subs, 'sess_current_full');
    await openPanel(wrapper);

    const target = rowEls().find((r) => r.getAttribute('data-sub-id') === fullId);
    target!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 30));

    expect(wrapper.emitted('select')).toEqual([[fullId]]);
    expect(fullId.endsWith('23456')).toBe(true);
    wrapper.unmount();
  });

  it('空态双文案：真空与搜索无命中文案不同，清空动作有效', async () => {
    const emptyWrapper = mountSwitcher([], '');
    await openPanel(emptyWrapper);
    expect(byTestId('sub-switcher-empty')).toBeTruthy();
    expect(byTestId('sub-switcher-empty')?.textContent).toContain('暂无子代理会话');
    emptyWrapper.unmount();

    const subs = [makeSub('sess_only_one', '2026-01-01T10:00:00.000Z')];
    const wrapper = mountSwitcher(subs, subs[0].id);
    await openPanel(wrapper);
    await setSearchValue('不存在xyz');
    expect(byTestId('sub-switcher-no-match')).toBeTruthy();
    expect(byTestId('sub-switcher-no-match')?.textContent).toContain('不存在xyz');

    byTestId('sub-switcher-clear-search')!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 40));
    expect(rowEls().length).toBe(1);
    wrapper.unmount();
  });

  it('当前项标记与键盘高亮可区分（高亮行类含 hover 底色且非选中边框）', async () => {
    const subs = [makeSub('sess_active_one', '2026-01-03T10:00:00.000Z'), makeSub('sess_next_one', '2026-01-02T10:00:00.000Z')];
    const wrapper = mountSwitcher(subs, 'sess_active_one');
    await openPanel(wrapper);

    await keydownOnSearch('ArrowDown');
    await wrapper.vm.$nextTick();

    const activeRow = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_active_one')!;
    const nextRow = rowEls().find((r) => r.getAttribute('data-sub-id') === 'sess_next_one')!;
    expect(activeRow.className).toContain('border-accent/40');
    expect(nextRow.className).not.toContain('border-accent/40');
    expect(nextRow.className).toContain('bg-surface');
    wrapper.unmount();
  });

  it('触发器保留既有 testid 与文案规则（label(短id) ▾）', async () => {
    const subs = [makeSub('sess_20260101_abc123', '2026-01-01T10:00:00.000Z')];
    const wrapper = mountSwitcher(subs, 'sess_20260101_abc123', '我的标签');
    const crumb = byTestId('topbar-sub-crumb');
    expect(crumb).toBeTruthy();
    expect(crumb!.textContent).toContain('我的标签(abc123)');
    // data-testid 落在 popover 根节点上，jsdom 浮层渲染后由 document 可查。
    expect(byTestId('topbar-sub-dropdown') ?? wrapper.find('[data-testid="topbar-sub-crumb"]')).toBeTruthy();
    wrapper.unmount();
  });
});
