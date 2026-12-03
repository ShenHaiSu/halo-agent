import { describe, expect, it } from 'vitest';
import { mount } from '@vue/test-utils';
import naive from 'naive-ui';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick } from 'vue';
import TimelineView from './TimelineView.vue';
import { TimelineViewKey, timelineViewFallback } from '@features/agent/composables/timelineViewKey';

function mountGlobalError(scenario: { hasActive: boolean; showHandoff: boolean; lastError: string; noticeInTurn: boolean }) {
  setActivePinia(createPinia());
  const stub = {
    ...timelineViewFallback(),
    summaryList: [],
    pendingUser: null,
    hasActiveTurn: scenario.hasActive,
    handoffActive: scenario.showHandoff,
    noticeInTurn: scenario.noticeInTurn,
    turnNotice: '',
    lastError: scenario.lastError,
    lastErrorInfo: null,
    lastRequestId: '',
    showRetry: !!scenario.lastError,
  };
  return mount(TimelineView, {
    props: { isEmpty: false, chatWidthMode: 'centered' },
    global: {
      plugins: [naive, createPinia()],
      provide: { [TimelineViewKey as unknown as string]: stub },
    },
  });
}

/** 全局区 alert：排除行内 user-turn-notice 容器内的同名实例。 */
function globalAlerts(wrapper: ReturnType<typeof mount>): ReturnType<typeof mount>[] {
  return wrapper.findAll('[data-testid="turn-error-alert"]').filter((w) => {
    try {
      return !w.element.closest('[data-testid="user-turn-notice"]');
    } catch {
      return true;
    }
  }) as unknown as ReturnType<typeof mount>[];
}

async function flush(): Promise<void> {
  await nextTick();
  await new Promise((r) => setTimeout(r, 0));
  await nextTick();
}

describe('TimelineView 全局错误兜底', () => {
  it('noticeInTurn=true 且零 delta 无挂载位时全局仍可见', async () => {
    const wrapper = mountGlobalError({ hasActive: false, showHandoff: false, lastError: '模型名写错（HTTP_404）', noticeInTurn: true });
    await flush();
    expect(wrapper.find('[data-testid="turn-error-alert"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="turn-error-alert"]').text()).toContain('模型名写错');
  });

  it('交接窗行内已挂载时全局去重隐藏', async () => {
    const wrapper = mountGlobalError({ hasActive: true, showHandoff: true, lastError: '模型名写错', noticeInTurn: true });
    await flush();
    expect(wrapper.find('[data-testid="turn-handoff"]').exists()).toBe(true);
    expect(globalAlerts(wrapper).length).toBe(0);
  });

  it('有活跃轮但无交接窗时全局仍可见（行内无挂载位）', async () => {
    const wrapper = mountGlobalError({ hasActive: true, showHandoff: false, lastError: '模型名写错', noticeInTurn: true });
    await flush();
    expect(wrapper.find('[data-testid="turn-error-alert"]').exists()).toBe(true);
  });

  it('零 delta 失败轮全局常驻（无活跃轮无交接窗）', async () => {
    const wrapper = mountGlobalError({ hasActive: false, showHandoff: false, lastError: '模型名写错', noticeInTurn: true });
    await flush();
    expect(wrapper.find('[data-testid="turn-error-alert"]').exists()).toBe(true);
  });

  it('开关关闭时全局仍可见', async () => {
    const wrapper = mountGlobalError({ hasActive: false, showHandoff: true, lastError: '密钥错误', noticeInTurn: false });
    await flush();
    expect(wrapper.find('[data-testid="turn-error-alert"]').exists()).toBe(true);
    expect(wrapper.find('[data-testid="turn-retry-btn"]').exists()).toBe(true);
  });
});
