import { reactive } from 'vue';
import { useMessage } from 'naive-ui';
import { getHostBridge } from '@shared/bridge/hostBridge';
import { roleplayErrorMessage } from '@shared/bridge/protocol/errors';
import type { SpaceBranchResult } from '@shared/bridge/protocol/hostApi';
import { useSpaceStore } from '@/stores/spaceStore';
import type { HistoryBranchContext, HistoryBranchPreview, HistoryBranchSnapshot } from '@features/session/utils/historyAnchor';
import type { TimelineDataSource } from './timelineDataSource';

export interface SpaceBranchPanelState {
  visible: boolean;
  target: HistoryBranchContext | null;
  snapshot: HistoryBranchSnapshot | null;
  loading: boolean;
  error: string | null;
  errorCode: string | null;
  disabledReason: string | null;
}

function errorInfo(error: unknown): { code?: string; message: string } {
  const value = error as { code?: unknown; message?: unknown };
  return {
    code: typeof value?.code === 'string' ? value.code : undefined,
    message: typeof value?.message === 'string' ? value.message : String(error || '分支失败'),
  };
}

function previewError(preview: HistoryBranchPreview): { code: string; message: string } | null {
  if (preview.setupComplete === false) {
    return { code: 'ROLEPLAY_BRANCH_UNCONFIGURED', message: roleplayErrorMessage('ROLEPLAY_BRANCH_UNCONFIGURED') };
  }
  if (preview.snapshotAvailable === false && !preview.errorCode) {
    return { code: 'ROLEPLAY_BRANCH_NO_SNAPSHOT', message: roleplayErrorMessage('ROLEPLAY_BRANCH_NO_SNAPSHOT') };
  }
  if (!preview.errorCode) return null;
  return { code: preview.errorCode, message: preview.errorMessage || roleplayErrorMessage(preview.errorCode, '分支失败') };
}

export function useSpaceBranch(dataSource?: TimelineDataSource) {
  const message = useMessage();
  const state = reactive<SpaceBranchPanelState>({
    visible: false,
    target: null,
    snapshot: null,
    loading: false,
    error: null,
    errorCode: null,
    disabledReason: null,
  });
  let previewSerial = 0;
  let confirming = false;

  function close(): void {
    if (confirming) return;
    previewSerial += 1;
    state.visible = false;
    state.target = null;
    state.snapshot = null;
    state.loading = false;
    state.error = null;
    state.errorCode = null;
    state.disabledReason = null;
  }

  function showPreviewError(context: HistoryBranchContext, code: string, text: string): void {
    state.target = { ...context, errorCode: code, errorMessage: text };
    state.errorCode = code;
    state.error = text;
    state.disabledReason = text;
    state.loading = false;
  }

  async function open(context: HistoryBranchContext | null): Promise<void> {
    const serial = ++previewSerial;
    state.visible = true;
    state.target = context;
    state.snapshot = context?.snapshot ?? null;
    state.loading = true;
    state.error = null;
    state.errorCode = null;
    state.disabledReason = null;
    if (!context?.sessionId || !context.anchorMessageId || context.setupComplete === false || context.errorCode) {
      const code = context?.errorCode || 'ROLEPLAY_BRANCH_UNCONFIGURED';
      showPreviewError(
        context || {
          sessionId: '',
          anchorMessageId: '',
          anchorText: '',
          turnNumber: 0,
        },
        code,
        roleplayErrorMessage(code)
      );
      return;
    }
    if (context.snapshotAvailable === false) {
      showPreviewError(context, 'ROLEPLAY_BRANCH_NO_SNAPSHOT', roleplayErrorMessage('ROLEPLAY_BRANCH_NO_SNAPSHOT'));
      return;
    }
    if (!dataSource?.getBranchPreview) {
      if (context.snapshot) {
        state.loading = false;
        return;
      }
      showPreviewError(context, 'ROLEPLAY_BRANCH_UNCONFIGURED', roleplayErrorMessage('ROLEPLAY_BRANCH_UNCONFIGURED'));
      return;
    }
    try {
      const preview = await dataSource.getBranchPreview(context);
      if (serial !== previewSerial) return;
      const failure = previewError(preview);
      const snapshot = preview.snapshot ?? context.snapshot ?? null;
      state.target = {
        ...context,
        ...preview,
        snapshot,
        snapshotAvailable: preview.snapshotAvailable ?? context.snapshotAvailable,
        provenance: preview.provenance ?? context.provenance,
      };
      state.snapshot = snapshot;
      if (failure) showPreviewError(state.target, failure.code, failure.message);
      else state.loading = false;
    } catch (error) {
      if (serial !== previewSerial) return;
      const info = errorInfo(error);
      state.error = info.message;
      state.errorCode = info.code || null;
      state.disabledReason = info.message;
      state.loading = false;
    }
  }

  function fail(code: string | undefined, text: string): void {
    state.errorCode = code || null;
    state.error = text || roleplayErrorMessage(code, '分支失败');
    state.loading = false;
    message.error(state.error);
  }

  async function completeBranch(result: SpaceBranchResult, context: HistoryBranchContext): Promise<void> {
    const space = dataSource?.spaceKind === 'roleplay' ? useSpaceStore() : null;
    space?.rememberBranchResult(result, context);
    if (dataSource?.onBranchSuccess) await dataSource.onBranchSuccess(result);
    else if (space) {
      space.switchSpace('roleplay');
      space.selectSpaceSession('roleplay', result.sessionId);
      await space.loadSpaceSessions('roleplay');
    }
  }

  async function confirm(): Promise<void> {
    const context = state.target;
    if (
      confirming ||
      state.loading ||
      state.disabledReason ||
      context?.errorCode ||
      context?.snapshotAvailable === false ||
      !context?.sessionId ||
      !context?.anchorMessageId
    )
      return;
    confirming = true;
    state.loading = true;
    state.error = null;
    state.errorCode = null;
    state.target = { ...context, errorCode: null, errorMessage: null };
    try {
      const request = {
        sessionId: context.sessionId,
        anchorMessageId: context.anchorMessageId,
        ...(context.title ? { title: context.title } : {}),
      };
      const response = await getHostBridge().branchSpaceSession(request);
      if (!response.ok || !response.data) {
        fail(response.code, response.message || roleplayErrorMessage(response.code, '分支失败'));
        return;
      }
      const result: SpaceBranchResult = response.data;
      if (!result.sessionId.startsWith('rp_') || result.sessionId === context.sessionId) {
        fail(undefined, '分支结果缺少独立角色扮演会话身份，未切换会话');
        return;
      }
      try {
        await completeBranch(result, context);
      } catch (error) {
        const info = errorInfo(error);
        state.visible = false;
        message.warning(`分支已创建，但切换失败：${info.message}`);
        return;
      }
      state.visible = false;
      message.success('分支已创建');
    } catch (error) {
      const info = errorInfo(error);
      fail(info.code, info.message || roleplayErrorMessage(info.code, '分支失败'));
    } finally {
      confirming = false;
      state.loading = false;
    }
  }

  return { state, open, close, confirm };
}
