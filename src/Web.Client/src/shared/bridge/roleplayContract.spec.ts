// @vitest-environment node
import { describe, expect, it } from 'vitest';
import { createHostBridgeApi } from './api';
import { ROLEPLAY_ERROR_CODES, roleplayErrorMessage, toBridgeError } from './protocol/errors';
import { BRIDGE_VERSION } from './protocol/version';
import type { BridgeTransport } from './transport/transport';

const FROZEN_CODES = [
  'ROLEPLAY_CONFIG_REQUIRED',
  'ROLEPLAY_CARD_LOCKED',
  'ROLEPLAY_TOOL_NOT_ALLOWED',
  'ROLEPLAY_TOOL_PARAM_DENIED',
  'ROLEPLAY_FIELD_NOT_WRITABLE',
  'ROLEPLAY_CROSS_SESSION_WRITE',
  'ROLEPLAY_WRITE_CONFLICT',
  'ROLEPLAY_STAGING_UNAVAILABLE',
  'ROLEPLAY_BRANCH_UNCONFIGURED',
  'ROLEPLAY_BRANCH_NO_SNAPSHOT',
  'ROLEPLAY_QUOTA_EXCEEDED',
] as const;

const SPACE_METHODS = [
  'createSpaceSession',
  'listSpaceSessions',
  'getSpaceConfig',
  'saveSpaceConfig',
  'previewSpacePrompt',
  'branchSpaceSession',
  'importRoleplayCard',
] as const;

function fakeTransport(onCall?: (method: string, args: unknown[]) => void): BridgeTransport {
  return {
    call: (async (method: string, ...args: unknown[]) => {
      onCall?.(method, args);
      return { ok: true, data: null };
    }) as BridgeTransport['call'],
    supports: () => true,
    version: async () => BRIDGE_VERSION,
  };
}

describe('空间会话桥契约（前后端冻结）', () => {
  it('协议版本为 3', () => {
    expect(BRIDGE_VERSION).toBe(3);
  });

  it('前端错误码清单与冻结清单一一对应', () => {
    expect([...ROLEPLAY_ERROR_CODES].sort()).toEqual([...FROZEN_CODES].sort());
  });

  it('错误码均被 BridgeErrorCode 接受且有用户可读文案', () => {
    for (const code of ROLEPLAY_ERROR_CODES) {
      expect(toBridgeError(code, code).code).toBe(code);
      expect(roleplayErrorMessage(code)).not.toBe('角色扮演操作失败');
    }
  });

  it('配额错误码仅登记一项、不产生运行期触发', () => {
    expect(ROLEPLAY_ERROR_CODES.filter((code) => code === 'ROLEPLAY_QUOTA_EXCEEDED')).toHaveLength(1);
  });

  it('HostBridgeApi 暴露全部空间会话方法', () => {
    const api = createHostBridgeApi(fakeTransport());
    for (const method of SPACE_METHODS) {
      expect(typeof api[method]).toBe('function');
    }
  });

  it('全部方法按小驼峰方法名经传输层直透', async () => {
    const calls: string[] = [];
    const api = createHostBridgeApi(fakeTransport((method) => calls.push(method)));

    await api.createSpaceSession({});
    await api.listSpaceSessions();
    await api.getSpaceConfig('rp_session');
    await api.saveSpaceConfig({ sessionId: 'rp_session' });
    await api.previewSpacePrompt({ sessionId: 'rp_session' });
    await api.branchSpaceSession({ sessionId: 'rp_session', anchorMessageId: 'msg_1' });
    await api.importRoleplayCard();

    expect(calls).toEqual([...SPACE_METHODS]);
  });
});
