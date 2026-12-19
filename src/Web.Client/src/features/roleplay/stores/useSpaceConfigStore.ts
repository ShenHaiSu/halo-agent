import { defineStore } from 'pinia';
import { ref, watch } from 'vue';
import { getHostBridge } from '@shared/bridge/hostBridge';
import type { SaveSpaceConfigRequest, SpaceConfigDto } from '@shared/bridge/protocol/hostApi';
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

export const useSpaceConfigStore = defineStore('spaceConfig', () => {
  const config = ref<SpaceConfigSnapshot | null>(null);
  const preview = ref<CardPreviewResult | null>(null);
  const loading = ref(false);
  const lastSessionId = ref('');
  const selectedTabBySpace = ref<Record<string, string>>({});

  // 世界书顺序由宿主下发，保存时原样回传，避免覆盖服务端既有顺序。
  let worldbookOrder: string[] = [];

  async function loadForSession(sessionId: string): Promise<void> {
    const sessionChanged = lastSessionId.value !== sessionId;
    lastSessionId.value = sessionId;
    if (sessionChanged) config.value = null;
    preview.value = null;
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
    if (!config.value) return;
    config.value.activeCardId = cardId;
    config.value.cardParseable = true;
  }

  function confirmWorldbook(mode: 'inherited' | 'none'): void {
    if (!config.value) return;
    config.value.worldbookConfirmed = true;
    config.value.worldbookSource = mode;
    markCompleteIfReady(config.value);
  }

  function confirmEvent(): void {
    if (!config.value) return;
    config.value.eventConfirmed = true;
    markCompleteIfReady(config.value);
  }

  function stageCardPreview(raw: string): void {
    preview.value = parseCardPreview(raw);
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
      activeCardId: cfg.activeCardId,
      cardMetadata: {
        displayName: cfg.cardDisplayName,
        avatarRef: cfg.cardAvatarRef,
        tags,
        note: cfg.cardNote,
      },
      worldbookOrder,
      setupComplete: cfg.setupComplete,
    };
    await getHostBridge().saveSpaceConfig(request);
  }

  return {
    config,
    preview,
    loading,
    lastSessionId,
    selectedTabBySpace,
    loadForSession,
    watchActiveSession,
    selectCard,
    confirmWorldbook,
    confirmEvent,
    stageCardPreview,
    updateMetadata,
    saveConfig,
  };
});
