/** 输入舱模式选项单测：两模式差异、发送路由、工作区身份隔离、模型配置共享。 */
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

vi.mock('@shared/bridge/api/agent', () => ({ startAgentTurn: vi.fn() }));
vi.mock('@shared/bridge/hostBridge', async (importOriginal) => {
  const orig = await importOriginal<typeof import('@shared/bridge/hostBridge')>();
  return { ...orig, getBridgeTransport: () => ({}) as never };
});

import { startAgentTurn } from '@shared/bridge/api/agent';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSpaceStore } from '@/stores/spaceStore';
import { useConfigStore } from '@/stores/configStore';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import type { SpaceConfigSnapshot } from '@features/roleplay/model/spaceConfig';
import { alwaysOk, codingComposerOptions, roleplayComposerOptions } from './composerOptions';

const mockedStart = vi.mocked(startAgentTurn);

function providersDoc(providerId: string, modelId: string): never {
  return {
    activeProviderId: providerId,
    activeModelId: modelId,
    providers: [
      {
        id: providerId,
        name: 'Provider',
        enabled: true,
        baseUrl: '',
        apiKeyEncrypted: '',
        proxyMode: 'System',
        enableCustomHeaders: false,
        customHeaders: [],
        models: [{ id: modelId, displayName: 'Model', protocol: 'OpenAI', maxContextTokens: 1000, maxOutputTokens: 1000, enabled: true }],
      },
    ],
  } as never;
}

function readyConfig(): SpaceConfigSnapshot {
  return {
    activeCardId: 'card-1',
    setupComplete: true,
    cardLocked: false,
    cardParseable: true,
    worldbookConfirmed: true,
    eventConfirmed: true,
    worldbookSource: 'inherited',
    hitCount: 0,
    trimCount: 0,
    cardDisplayName: '',
    cardAvatarRef: '',
    cardTagsJson: '[]',
    cardNote: '',
    personalityFields: {},
  };
}

beforeEach(() => {
  setActivePinia(createPinia());
  mockedStart.mockReset();
  mockedStart.mockResolvedValue({ ok: true, code: '', message: '', data: 't1' });
  useConfigStore().providersDoc = providersDoc('p1', 'm1');
  const workspace = useWorkspaceStore();
  workspace.activeWorkspaceId = 'w1';
  workspace.activeSessionId = 's1';
  useSpaceStore().activeSessionId = 'rp_1';
  useSpaceConfigStore().config = readyConfig();
});

describe('输入舱模式选项', () => {
  it('coding 显示工具 chips、非领域工具；roleplay 反之', () => {
    const coding = codingComposerOptions();
    const roleplay = roleplayComposerOptions();
    expect(coding.showToolChips).toBe(true);
    expect(coding.domainTools).toBe(false);
    expect(roleplay.showToolChips).toBe(false);
    expect(roleplay.domainTools).toBe(true);
  });

  it('coding preflight 恒 ok；roleplay 无配置视为三项缺失、就绪配置放行', async () => {
    expect(await alwaysOk()).toEqual({ ok: true, missing: [] });
    expect(await codingComposerOptions().preflight()).toEqual({ ok: true, missing: [] });
    useSpaceConfigStore().config = null;
    expect(await roleplayComposerOptions().preflight()).toEqual({ ok: false, missing: ['card', 'worldbook', 'event'] });
    useSpaceConfigStore().config = { ...readyConfig(), setupComplete: false, cardParseable: false };
    const blocked = await roleplayComposerOptions().preflight();
    expect(blocked.ok).toBe(false);
    expect(blocked.missing).toContain('card');
    useSpaceConfigStore().config = readyConfig();
    expect(await roleplayComposerOptions().preflight()).toEqual({ ok: true, missing: [] });
  });

  it('coding 发送经 startAgentTurn，workspaceId/sessionId 来自 workspaceStore', async () => {
    const res = await codingComposerOptions().submit('hello coding');
    expect(res.ok).toBe(true);
    expect(mockedStart).toHaveBeenCalledTimes(1);
    const params = mockedStart.mock.calls[0]?.[1] as unknown as Record<string, unknown>;
    expect(params['workspaceId']).toBe('w1');
    expect(params['sessionId']).toBe('s1');
    expect(params['userText']).toBe('hello coding');
  });

  it('roleplay 发送经 startAgentTurn，sessionId 取 spaceStore 且工作区身份前后不变', async () => {
    const workspace = useWorkspaceStore();
    const beforeWorkspace = workspace.activeWorkspaceId;
    const beforeSession = workspace.activeSessionId;
    const res = await roleplayComposerOptions().submit('hello roleplay');
    expect(res.ok).toBe(true);
    expect(mockedStart).toHaveBeenCalledTimes(1);
    const params = mockedStart.mock.calls[0]?.[1] as unknown as Record<string, unknown>;
    expect(params['sessionId']).toBe('rp_1');
    expect(params['workspaceId']).toBe('rp:rp_1');
    expect(params['userText']).toBe('hello roleplay');
    expect(workspace.activeWorkspaceId).toBe(beforeWorkspace);
    expect(workspace.activeSessionId).toBe(beforeSession);
  });

  it('两模式 submit 读同一 configStore 模型标识，切换后同步、无副本', async () => {
    await codingComposerOptions().submit('a');
    await roleplayComposerOptions().submit('b');
    const codingParams = mockedStart.mock.calls[0]?.[1] as unknown as Record<string, unknown>;
    const roleplayParams = mockedStart.mock.calls[1]?.[1] as unknown as Record<string, unknown>;
    expect(codingParams['providerId']).toBe('p1');
    expect(codingParams['modelId']).toBe('m1');
    expect(roleplayParams['providerId']).toBe('p1');
    expect(roleplayParams['modelId']).toBe('m1');

    useConfigStore().providersDoc = providersDoc('p2', 'm2');
    await codingComposerOptions().submit('c');
    await roleplayComposerOptions().submit('d');
    const codingParams2 = mockedStart.mock.calls[2]?.[1] as unknown as Record<string, unknown>;
    const roleplayParams2 = mockedStart.mock.calls[3]?.[1] as unknown as Record<string, unknown>;
    expect(codingParams2['providerId']).toBe('p2');
    expect(codingParams2['modelId']).toBe('m2');
    expect(roleplayParams2['providerId']).toBe('p2');
    expect(roleplayParams2['modelId']).toBe('m2');
  });

  it('roleplay 发送传 rp: 前缀虚拟工作区 id，sessionId 保持裸 rp_', async () => {
    useSpaceStore().activeSessionId = 'rp_token';
    await roleplayComposerOptions().submit('hello');
    const params = mockedStart.mock.calls[0]?.[1] as unknown as Record<string, unknown>;
    expect(params['workspaceId']).toBe('rp:rp_token');
    expect(params['sessionId']).toBe('rp_token');
    expect(String(params['workspaceId'])).toMatch(/^rp:rp_/);
    expect(String(params['sessionId'])).toMatch(/^rp_/);
  });
});
