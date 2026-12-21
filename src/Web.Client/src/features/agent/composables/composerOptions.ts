/** 输入舱模式契约：coding 与 roleplay 共用同一展示组件，差异由注入选项表达。
 * 发送统一走桥的对象参 startAgentTurn；roleplay 传 rp: 前缀虚拟工作区 id 让后端路由到空间独立库，
 * 会话身份仍取空间 store 的裸 rp_ id，不读、不写 workspaceStore 身份。
 */
import { startAgentTurn } from '@shared/bridge/api/agent';
import { getBridgeTransport } from '@shared/bridge/hostBridge';
import { useWorkspaceStore } from '@/stores/workspaceStore';
import { useSpaceStore } from '@/stores/spaceStore';
import { useConfigStore } from '@/stores/configStore';
import { useSpaceConfigStore } from '@features/roleplay/stores/useSpaceConfigStore';
import { missingConfigSections } from '@features/roleplay/model/spaceConfig';
import { encodeRoleplayWorkspaceId } from '@features/roleplay/utils/encodeRoleplayWorkspaceId';

export interface PreflightResult {
  ok: boolean;
  missing: string[];
}

export interface SubmitResult {
  ok: boolean;
  code?: string;
  message?: string;
}

export interface ComposerOptions {
  showToolChips: boolean;
  domainTools: boolean;
  preflight(): Promise<PreflightResult>;
  submit(text: string): Promise<SubmitResult>;
}

/** 恒通过门禁：coding 无领域配置前置条件；roleplay 真门禁在发送门禁阶段替换本占位。 */
export const alwaysOk = async (): Promise<PreflightResult> => ({ ok: true, missing: [] });

/** roleplay 真门禁：读空间配置快照，三项齐全且完成标记/卡可解析就绪才放行；无配置视为三项缺失。 */
export async function roleplayPreflight(): Promise<PreflightResult> {
  const cfg = useSpaceConfigStore().config;
  if (!cfg) return { ok: false, missing: ['card', 'worldbook', 'event'] };
  const missing = missingConfigSections(cfg);
  return { ok: missing.length === 0 && cfg.setupComplete && cfg.cardParseable, missing };
}

/** 模型标识取全局 configStore，两模式共享同一真相、零副本。 */
function modelSelection(): { providerId?: string; modelId?: string } {
  const config = useConfigStore();
  return { providerId: config.activeProvider?.id, modelId: config.activeModel?.id };
}

/** 桥响应收敛为 SubmitResult（仅留状态与错误提示，丢弃 data）。 */
function toSubmitResult(res: { ok: boolean; code?: string; message?: string }): SubmitResult {
  return { ok: res.ok, code: res.code, message: res.message };
}

/** coding 模式：工具 chips 可见，会话身份取 workspaceStore，发送走对象参 startAgentTurn。 */
export function codingComposerOptions(): ComposerOptions {
  return {
    showToolChips: true,
    domainTools: false,
    preflight: alwaysOk,
    async submit(text: string): Promise<SubmitResult> {
      const workspace = useWorkspaceStore();
      const { providerId, modelId } = modelSelection();
      const res = await startAgentTurn(getBridgeTransport(), {
        workspaceId: workspace.activeWorkspaceId,
        sessionId: workspace.activeSessionId,
        userText: text,
        providerId,
        modelId,
      });
      return toSubmitResult(res);
    },
  };
}

/** roleplay 模式：隐藏通用工具 chips、声明领域工具；会话身份仅取 spaceStore 的裸 rp_ 会话。
 * workspaceId 传 rp: 前缀虚拟工作区 id（由 rp_ 会话 id 编码），后端据此路由到 roleplay 独立库；
 * 不读、不写 workspaceStore 身份。
 */
export function roleplayComposerOptions(): ComposerOptions {
  return {
    showToolChips: false,
    domainTools: true,
    preflight: roleplayPreflight,
    async submit(text: string): Promise<SubmitResult> {
      const space = useSpaceStore();
      const { providerId, modelId } = modelSelection();
      const res = await startAgentTurn(getBridgeTransport(), {
        workspaceId: encodeRoleplayWorkspaceId(space.activeSessionId),
        sessionId: space.activeSessionId,
        userText: text,
        providerId,
        modelId,
      });
      return toSubmitResult(res);
    },
  };
}
