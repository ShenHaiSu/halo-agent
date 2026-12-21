import { defineStore } from 'pinia';
import { ref, watch } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type { SaveSpaceConfigRequest, SpaceConfigDto } from '@shared/bridge/protocol/hostApi';
import { roleplayErrorMessage } from '@shared/bridge/protocol/errors';
import { canCompleteConfig, type SpaceConfigSnapshot } from '@features/roleplay/model/spaceConfig';
import { parseCardPreview, type CardPreviewResult } from '@features/roleplay/utils/cardPreview';

/**
 * 宿主配置 DTO 到前端快照的映射。
 * 独立配置库没有 cardParseable、三项确认与世界书来源的独立列，故按完成标记与卡存在性派生：
 * 已完成的配置视为三项齐全、卡可解析，有卡则默认继承卡自带世界书；未完成的配置只认卡存在性，
 * 世界书与事件留待用户逐项确认。命中/裁剪计数与人格字段属运行时数据，不从持久化配置读取。
 */
function snapshotFromDto(dto: SpaceConfigDto): SpaceConfigSnapshot {
  const hasCard = Boolean(dto.activeCardId);
  const completed = dto.setupComplete;
  return {
    activeCardId: dto.activeCardId ?? null,
    setupComplete: completed,
    cardLocked: dto.cardLocked,
    cardParseable: completed || hasCard,
    worldbookConfirmed: completed,
    eventConfirmed: completed,
    worldbookSource: completed && hasCard ? 'inherited' : 'none',
    hitCount: 0,
    trimCount: 0,
    cardDisplayName: dto.cardMetadata?.displayName ?? '',
    cardAvatarRef: dto.cardMetadata?.avatarRef ?? '',
    cardTagsJson: JSON.stringify(dto.cardMetadata?.tags ?? []),
    cardNote: dto.cardMetadata?.note ?? '',
    personalityFields: {},
  };
}

/** 逐项确认齐全后兑现完成标记：选卡动作本身不改完成态，由确认动作负责收尾。 */
function markCompleteIfReady(config: SpaceConfigSnapshot): void {
  if (canCompleteConfig(config)) config.setupComplete = true;
}

/** 锁定后提交被拒的可读提示：唯一逃生路径为硬删除会话重建，无换卡窗口。 */
const LOCKED_CARD_ESCAPE_MESSAGE = '角色卡已锁定，如需更换请删除会话重建';

/** 后端拒绝人格字段写入或换卡时返回的错误码，统一映射为逃生路径提示。 */
const LOCK_REJECTION_CODES: ReadonlySet<string> = new Set(['ROLEPLAY_CARD_LOCKED', 'ROLEPLAY_FIELD_NOT_WRITABLE']);

/** 消费后端错误码为 UI 提示：锁定类错误走逃生路径文案，其余复用桥协议文案。 */
function saveErrorMessage(res?: { code?: string; message?: string } | null): string {
  if (res?.code && LOCK_REJECTION_CODES.has(res.code)) return LOCKED_CARD_ESCAPE_MESSAGE;
  return res?.message || roleplayErrorMessage(res?.code, '角色卡保存失败，请稍后重试');
}

/**
 * 导入好卡后为会话分配稳定的卡标识。卡文件本身不产标识（坏卡不得落 activeCardId），
 * 标识由前端在确认导入这一刻生成，随配置落库写入 session_config.active_card_id。
 * 卡库行（人格字段进 prompt）属后续能力，此处只建立发送门禁所需的绑定关系。
 */
function newActiveCardId(name?: string): string {
  const stamp = Date.now().toString(36);
  const salt = Math.random().toString(36).slice(2, 8);
  const label = (name || 'card').replace(/[^A-Za-z0-9_-]/g, '').slice(0, 16) || 'card';
  return `card_${label}_${stamp}_${salt}`;
}

export const useSpaceConfigStore = defineStore('spaceConfig', () => {
  const config = ref<SpaceConfigSnapshot | null>(null);
  const preview = ref<CardPreviewResult | null>(null);
  const loading = ref(false);
  const lastSessionId = ref('');
  const selectedTabBySpace = ref<Record<string, string>>({});
  /** 最近一次保存被拒的可读提示，供配置面板展示；切换会话或保存成功即清空。 */
  const saveError = ref<string | null>(null);

  // 世界书顺序由宿主下发，保存时原样回传，避免覆盖服务端既有顺序。
  let worldbookOrder: string[] = [];

  async function loadForSession(sessionId: string): Promise<void> {
    const sessionChanged = lastSessionId.value !== sessionId;
    lastSessionId.value = sessionId;
    if (sessionChanged) config.value = null;
    preview.value = null;
    saveError.value = null;
    worldbookOrder = [];
    if (!sessionId) return;

    loading.value = true;
    try {
      const res = await getHostBridge().getSpaceConfig(sessionId);
      const dto = res.ok && res.data ? res.data : null;
      worldbookOrder = dto ? [...dto.worldbookOrder] : [];
      config.value = dto ? snapshotFromDto(dto) : null;
    } catch (e) {
      console.warn('[useSpaceConfigStore] getSpaceConfig failed:', e);
      config.value = null;
      worldbookOrder = [];
    } finally {
      loading.value = false;
    }
  }

  function watchActiveSession(source: () => string): void {
    watch(
      source,
      () => {
        void loadForSession(source());
      },
      { flush: 'sync' }
    );
  }

  function selectCard(cardId: string): void {
    if (!config.value || config.value.cardLocked) return;
    config.value.activeCardId = cardId;
    config.value.cardParseable = true;
  }

  function confirmWorldbook(mode: 'inherited' | 'none'): void {
    if (!config.value) return;
    config.value.worldbookConfirmed = true;
    config.value.worldbookSource = mode;
    markCompleteIfReady(config.value);
    // 确认即落库：后端 preflight 只读 session_config.setup_complete，
    // 不落库则发送永远被 ROLEPLAY_CONFIG_REQUIRED 拒绝。
    void saveConfig();
  }

  function confirmEvent(): void {
    if (!config.value) return;
    config.value.eventConfirmed = true;
    markCompleteIfReady(config.value);
    void saveConfig();
  }

  function stageCardPreview(raw: string): void {
    preview.value = parseCardPreview(raw);
  }

  /** 通知后端弹出文件选择器，读取并解析 PNG/JSON 角色卡，返回预览结果。前端不碰文件字节。 */
  async function importCardFromFile(): Promise<CardPreviewResult | null> {
    try {
      const res = await getHostBridge().importRoleplayCard();
      if (!res.ok || !res.data) {
        preview.value = { ok: false, reason: res.message ?? res.code ?? '导入失败' };
        return preview.value;
      }
      preview.value = res.data;
      return preview.value;
    } catch (e) {
      console.warn('[useSpaceConfigStore] importCardFromFile failed:', e);
      preview.value = { ok: false, reason: '桥调用失败，请稍后重试' };
      return preview.value;
    }
  }

  /** 将当前预览结果写入配置快照（卡名、人格字段摘要），用户确认后调用。 */
  function applyCardPreview(): void {
    const p = preview.value;
    if (!config.value) return;
    if (!p || !p.ok) {
      preview.value = null;
      return;
    }
    config.value.cardDisplayName = p.name ?? '';
    if (p.personalityFields) {
      config.value.personalityFields = { ...config.value.personalityFields, ...p.personalityFields };
    }
    // 预览本身不产卡标识；确认导入这一刻才为尚未绑定的会话建立卡绑定，
    // 使 canCompleteConfig 可满足、发送门禁可放行。已绑定会话不覆盖（换卡走 selectCard）。
    if (!config.value.activeCardId) {
      config.value.activeCardId = newActiveCardId(p.name);
    }
    config.value.cardParseable = true;
    preview.value = null;
  }

  function updateMetadata(patch: Pick<SpaceConfigSnapshot, 'cardDisplayName' | 'cardAvatarRef' | 'cardTagsJson' | 'cardNote'>): void {
    if (!config.value) return;
    config.value.cardDisplayName = patch.cardDisplayName;
    config.value.cardAvatarRef = patch.cardAvatarRef;
    config.value.cardTagsJson = patch.cardTagsJson;
    config.value.cardNote = patch.cardNote;
  }

  async function saveConfig(): Promise<void> {
    if (!config.value) return;
    markCompleteIfReady(config.value);
    const cfg = config.value;

    let tags: string[] = [];
    try {
      const parsed: unknown = JSON.parse(cfg.cardTagsJson);
      if (Array.isArray(parsed)) tags = parsed.filter((tag): tag is string => typeof tag === 'string');
    } catch (e) {
      console.warn('[useSpaceConfigStore] 标签 JSON 无法解析，按空标签保存:', e);
    }

    const request: SaveSpaceConfigRequest = {
      sessionId: lastSessionId.value,
      cardMetadata: {
        displayName: cfg.cardDisplayName,
        avatarRef: cfg.cardAvatarRef,
        tags,
        note: cfg.cardNote,
      },
      worldbookOrder,
      setupComplete: cfg.setupComplete,
    };
    // 人格字段（换卡绑定）锁定后由前端先行拦截、不提交；元数据字段放行，后端仍为真相源。
    if (!cfg.cardLocked) request.activeCardId = cfg.activeCardId;

    const res = await getHostBridge().saveSpaceConfig(request);
    saveError.value = res?.ok ? null : saveErrorMessage(res);
  }

  return {
    config,
    preview,
    loading,
    saveError,
    lastSessionId,
    selectedTabBySpace,
    loadForSession,
    watchActiveSession,
    selectCard,
    confirmWorldbook,
    confirmEvent,
    stageCardPreview,
    importCardFromFile,
    applyCardPreview,
    updateMetadata,
    saveConfig,
  };
});
