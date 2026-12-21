import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useSpaceStore } from '@/stores/spaceStore';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { activeSessionId, activeWorkspaceId } from '@features/agent/stores/model';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';

const bridge = vi.hoisted(() => ({
  getSpaceConfig: vi.fn(),
  saveSpaceConfig: vi.fn(),
  listSpaceSessions: vi.fn(),
  importRoleplayCard: vi.fn(),
}));

vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return {
    ...actual,
    getHostBridge: () => ({
      getSpaceConfig: bridge.getSpaceConfig,
      saveSpaceConfig: bridge.saveSpaceConfig,
      listSpaceSessions: bridge.listSpaceSessions,
      importRoleplayCard: bridge.importRoleplayCard,
    }),
  };
});

const dtoOf = (id: string) => ({
  sessionId: id,
  setupComplete: false,
  cardLocked: false,
  activeCardId: `card_${id}`,
  cardMetadata: {
    displayName: `名_${id}`,
    avatarRef: `头像_${id}`,
    tags: [`标签_${id}`],
    note: `备注_${id}`,
  },
  worldbookOrder: [`书_${id}`],
  stateJson: '{}',
  providerId: 'p1',
  modelId: 'm1',
  updatedAtUtc: '2026-01-01T00:00:00Z',
});

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('角色扮演配置 store', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.resetAllMocks();
    activeSessionId.value = 'coding-session';
    activeWorkspaceId.value = 'ws-coding';
  });

  it('loadForSession 映射宿主配置为前端快照并派生未完成确认态', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');
    expect(bridge.getSpaceConfig).toHaveBeenCalledWith('rp_a');
    expect(store.lastSessionId).toBe('rp_a');
    expect(store.config?.activeCardId).toBe('card_rp_a');
    expect(store.config?.cardDisplayName).toBe('名_rp_a');
    expect(store.config?.cardTagsJson).toBe('["标签_rp_a"]');
    expect(store.config?.cardParseable).toBe(true);
    expect(store.config?.worldbookConfirmed).toBe(false);
    expect(store.config?.eventConfirmed).toBe(false);
    expect(store.config?.worldbookSource).toBe('none');
    expect(store.loading).toBe(false);
  });

  it('已完成配置派生三项确认齐全与继承来源', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: { ...dtoOf('rp_done'), setupComplete: true } });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_done');
    expect(store.config?.setupComplete).toBe(true);
    expect(store.config?.cardParseable).toBe(true);
    expect(store.config?.worldbookConfirmed).toBe(true);
    expect(store.config?.eventConfirmed).toBe(true);
    expect(store.config?.worldbookSource).toBe('inherited');
  });

  it('切换会话重载配置，A 会话编辑不残留到 B', async () => {
    bridge.getSpaceConfig.mockImplementation(async (id: string) => ({ ok: true, data: dtoOf(id) }));
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');
    expect(store.config?.cardDisplayName).toBe('名_rp_a');

    store.updateMetadata({ cardDisplayName: '脏数据_A', cardAvatarRef: 'x', cardTagsJson: '[]', cardNote: 'y' });
    expect(store.config?.cardDisplayName).toBe('脏数据_A');

    await store.loadForSession('rp_b');
    expect(store.config?.cardDisplayName).toBe('名_rp_b');
    expect(store.config?.activeCardId).toBe('card_rp_b');
    expect(bridge.getSpaceConfig).toHaveBeenCalledWith('rp_b');
  });

  it('watchActiveSession 跟随独立会话身份同步重载', async () => {
    bridge.getSpaceConfig.mockImplementation(async (id: string) => ({ ok: true, data: dtoOf(id) }));
    const space = useSpaceStore();
    const store = useSpaceConfigStore();
    store.watchActiveSession(() => space.activeSessionId);

    space.activeSessionId = 'rp_a';
    await flush();
    expect(bridge.getSpaceConfig).toHaveBeenCalledWith('rp_a');
    expect(store.config?.activeCardId).toBe('card_rp_a');
  });

  it('空会话 id 或桥失败时清空配置且不残留旧值', async () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const store = useSpaceConfigStore();
    await store.loadForSession('');
    expect(store.config).toBeNull();
    expect(bridge.getSpaceConfig).not.toHaveBeenCalled();

    bridge.getSpaceConfig.mockRejectedValue(new Error('bridge down'));
    await store.loadForSession('rp_a');
    expect(warn).toHaveBeenCalled();
    expect(store.config).toBeNull();
    warn.mockRestore();
  });

  it('saveConfig 经桥写独立配置，元数据四字段落 cardMetadata 且不改工作区与模型转发', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    bridge.saveSpaceConfig.mockResolvedValue({ ok: true });
    const store = useSpaceConfigStore();
    const ws = useWorkspaceStore();
    const wsSnap = ws.activeWorkspaceId;
    const modelSessionSnap = activeSessionId.value;
    const modelWorkspaceSnap = activeWorkspaceId.value;

    await store.loadForSession('rp_a');
    store.updateMetadata({
      cardDisplayName: '新名',
      cardAvatarRef: '新头像',
      cardTagsJson: '["甲","乙"]',
      cardNote: '新备注',
    });
    await store.saveConfig();

    expect(bridge.saveSpaceConfig).toHaveBeenCalledTimes(1);
    const request = bridge.saveSpaceConfig.mock.calls[0][0];
    expect(request).toEqual({
      sessionId: 'rp_a',
      activeCardId: 'card_rp_a',
      cardMetadata: {
        displayName: '新名',
        avatarRef: '新头像',
        tags: ['甲', '乙'],
        note: '新备注',
      },
      worldbookOrder: ['书_rp_a'],
      setupComplete: false,
    });
    expect(Object.keys(request).sort()).toEqual(['activeCardId', 'cardMetadata', 'sessionId', 'setupComplete', 'worldbookOrder'].sort());
    expect(ws.activeWorkspaceId).toBe(wsSnap);
    expect(activeSessionId.value).toBe(modelSessionSnap);
    expect(activeWorkspaceId.value).toBe(modelWorkspaceSnap);
  });

  it('locked 后 saveConfig 只提交元数据字段，不提交人格字段（换卡绑定）且不写工作区身份', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: { ...dtoOf('rp_lock'), cardLocked: true } });
    bridge.saveSpaceConfig.mockResolvedValue({ ok: true });
    const store = useSpaceConfigStore();
    const ws = useWorkspaceStore();
    const wsSnap = ws.activeWorkspaceId;
    const modelSessionSnap = activeSessionId.value;
    const modelWorkspaceSnap = activeWorkspaceId.value;

    await store.loadForSession('rp_lock');
    store.updateMetadata({ cardDisplayName: '锁定后改名', cardAvatarRef: '头像', cardTagsJson: '["甲"]', cardNote: '备注' });
    await store.saveConfig();

    const request = bridge.saveSpaceConfig.mock.calls[0][0];
    expect(request).not.toHaveProperty('activeCardId');
    expect(request.cardMetadata.displayName).toBe('锁定后改名');
    expect(request).not.toHaveProperty('activeWorkspaceId');
    expect(Object.keys(request).sort()).toEqual(['cardMetadata', 'sessionId', 'setupComplete', 'worldbookOrder'].sort());
    expect(ws.activeWorkspaceId).toBe(wsSnap);
    expect(activeSessionId.value).toBe(modelSessionSnap);
    expect(activeWorkspaceId.value).toBe(modelWorkspaceSnap);
    expect(store.saveError).toBeNull();
  });

  it('锁定类错误码映射为删除会话重建的可读提示，成功保存清空提示', async () => {
    for (const code of ['ROLEPLAY_CARD_LOCKED', 'ROLEPLAY_FIELD_NOT_WRITABLE']) {
      setActivePinia(createPinia());
      vi.resetAllMocks();
      bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
      bridge.saveSpaceConfig.mockResolvedValue({ ok: false, code, message: '后端原始错误' });
      const store = useSpaceConfigStore();
      await store.loadForSession('rp_a');
      await store.saveConfig();
      expect(store.saveError).toBe('角色卡已锁定，如需更换请删除会话重建');

      bridge.saveSpaceConfig.mockResolvedValue({ ok: true });
      await store.saveConfig();
      expect(store.saveError).toBeNull();
    }
  });

  it('locked 后 selectCard 被前置拦截，换卡不改动人格载体', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: { ...dtoOf('rp_lock'), cardLocked: true } });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_lock');
    const before = store.config?.activeCardId;

    store.selectCard('card_replacement');
    expect(store.config?.activeCardId).toBe(before);
  });

  it('逐项确认齐全后兑现完成标记，选卡本身不改完成态', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');

    store.selectCard('card_new');
    expect(store.config?.activeCardId).toBe('card_new');
    expect(store.config?.cardParseable).toBe(true);
    expect(store.config?.setupComplete).toBe(false);

    store.confirmWorldbook('inherited');
    expect(store.config?.worldbookSource).toBe('inherited');
    expect(store.config?.setupComplete).toBe(false);
    store.confirmEvent();
    expect(store.config?.eventConfirmed).toBe(true);
    expect(store.config?.setupComplete).toBe(true);
  });

  it('stageCardPreview 坏卡不动配置、好卡只写预览不落卡标识', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');
    const beforeCard = store.config?.activeCardId;
    const beforeName = store.config?.cardDisplayName;

    store.stageCardPreview('{坏卡');
    expect(store.preview?.ok).toBe(false);
    expect(store.config?.activeCardId).toBe(beforeCard);
    expect(store.config?.cardDisplayName).toBe(beforeName);

    store.stageCardPreview('{"name":"新卡","description":"友善"}');
    expect(store.preview?.ok).toBe(true);
    expect(store.preview?.name).toBe('新卡');
    expect(store.preview).not.toHaveProperty('activeCardId');
    expect(store.config?.activeCardId).toBe(beforeCard);
  });

  it('importCardFromFile 好卡产出预览且不落配置，坏卡返回失败原因', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    bridge.importRoleplayCard.mockResolvedValue({
      ok: true,
      data: { ok: true, name: '新卡', personalityFields: { description: '友善', personality: '温柔' } },
    });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');

    const result = await store.importCardFromFile();
    expect(bridge.importRoleplayCard).toHaveBeenCalledTimes(1);
    expect(result?.ok).toBe(true);
    expect(result?.name).toBe('新卡');
    expect(store.config?.cardDisplayName).toBe('名_rp_a'); // 配置未被改动
    expect(store.preview?.ok).toBe(true);

    bridge.importRoleplayCard.mockResolvedValue({
      ok: false,
      reason: '角色卡不是合法 JSON',
    });
    const badResult = await store.importCardFromFile();
    expect(badResult?.ok).toBe(false);
    expect(badResult?.reason).toBeTruthy();
  });

  it('importCardFromFile 坏卡文案优先取 message，不暴露内部错误码', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    bridge.importRoleplayCard.mockResolvedValue({
      ok: false,
      code: 'ROLECARD_NO_RECOGNIZABLE_FIELD',
      message: '缺少可识别的角色卡字段（name/description/personality）',
    });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');

    const result = await store.importCardFromFile();
    expect(result?.ok).toBe(false);
    expect(result?.reason).toBe('缺少可识别的角色卡字段（name/description/personality）');
    expect(result?.reason).not.toContain('ROLECARD_');
  });

  it('applyCardPreview 将预览卡名与人格字段写入配置并清空预览', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');

    store.stageCardPreview('{"name":"新卡","description":"友善","personality":"温柔"}');
    expect(store.preview?.ok).toBe(true);

    store.applyCardPreview();
    expect(store.config?.cardDisplayName).toBe('新卡');
    expect(store.config?.personalityFields?.description).toBe('友善');
    expect(store.config?.personalityFields?.personality).toBe('温柔');
    expect(store.preview).toBeNull();
  });

  it('applyCardPreview 无预览或预览失败时不做任何事', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');

    const beforeName = store.config?.cardDisplayName;
    store.applyCardPreview();
    expect(store.config?.cardDisplayName).toBe(beforeName);

    store.stageCardPreview('{坏卡');
    expect(store.preview?.ok).toBe(false);
    store.applyCardPreview();
    expect(store.config?.cardDisplayName).toBe(beforeName);
    expect(store.preview).toBeNull();
  });

  it('未绑定会话确认导入卡后生成卡绑定与可解析标记，解发送门禁', async () => {
    bridge.getSpaceConfig.mockResolvedValue({
      ok: true,
      data: { ...dtoOf('rp_new'), activeCardId: null },
    });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_new');
    expect(store.config?.activeCardId).toBeNull();

    store.stageCardPreview('{"name":"新卡","description":"友善","personality":"温柔"}');
    store.applyCardPreview();

    expect(store.config?.activeCardId).toMatch(/^card_/);
    expect(store.config?.cardParseable).toBe(true);
    expect(store.config?.cardDisplayName).toBe('新卡');
  });

  it('已绑定会话确认导入卡不覆盖既有卡标识', async () => {
    bridge.getSpaceConfig.mockResolvedValue({ ok: true, data: dtoOf('rp_a') });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_a');
    const before = store.config?.activeCardId;

    store.stageCardPreview('{"name":"另一张卡","description":"友善"}');
    store.applyCardPreview();
    expect(store.config?.activeCardId).toBe(before);
  });

  it('逐项确认即落库：世界书与事件确认后后端收到 setupComplete 与卡绑定', async () => {
    bridge.getSpaceConfig.mockResolvedValue({
      ok: true,
      data: { ...dtoOf('rp_ready'), activeCardId: null, worldbookOrder: [] },
    });
    bridge.saveSpaceConfig.mockResolvedValue({ ok: true });
    const store = useSpaceConfigStore();
    await store.loadForSession('rp_ready');
    store.stageCardPreview('{"name":"卡","description":"友善"}');
    store.applyCardPreview();

    store.confirmWorldbook('inherited');
    store.confirmEvent();
    await flush();

    expect(bridge.saveSpaceConfig).toHaveBeenCalled();
    const last = bridge.saveSpaceConfig.mock.calls.at(-1)?.[0];
    expect(last.setupComplete).toBe(true);
    expect(last.activeCardId).toMatch(/^card_/);
  });
});
