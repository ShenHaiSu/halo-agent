/** 角色扮演会话配置的前端快照：字段一一对应独立配置库 session_config 的持久化列。 */
export interface SpaceConfigSnapshot {
  activeCardId: string | null;
  setupComplete: boolean;
  cardLocked: boolean;
  cardParseable: boolean;
  worldbookConfirmed: boolean;
  eventConfirmed: boolean;
  worldbookSource: 'inherited' | 'model' | 'manual' | 'none';
  hitCount: number;
  trimCount: number;
  cardDisplayName: string;
  cardAvatarRef: string;
  cardTagsJson: string;
  cardNote: string;
  personalityFields: Readonly<Record<string, string>>;
}

/** 配置呈现态：锁定为只读呈现，其余三态可判。 */
export type ConfigState = 'unconfigured' | 'configuring' | 'ready' | 'locked';

/** 逐项确认的三个配置分区。 */
export type ConfigSectionKey = 'card' | 'worldbook' | 'event';

/** 按锁定标记、完成标记、卡存在性依次判定配置态；只读入参，不写任何 store。 */
export function deriveConfigState(cfg: SpaceConfigSnapshot): ConfigState {
  if (cfg.cardLocked) return 'locked';
  if (cfg.setupComplete) return 'ready';
  if (cfg.activeCardId) return 'configuring';
  return 'unconfigured';
}

/** 返回尚未确认的分区，供右栏状态点与发送前置校验复用。 */
export function missingConfigSections(cfg: SpaceConfigSnapshot): ConfigSectionKey[] {
  const missing: ConfigSectionKey[] = [];
  if (!cfg.activeCardId || !cfg.cardParseable) missing.push('card');
  if (!cfg.worldbookConfirmed) missing.push('worldbook');
  if (!cfg.eventConfirmed) missing.push('event');
  return missing;
}

/** 卡非空且可解析、世界书与事件均已确认时，才允许标记配置完成。 */
export function canCompleteConfig(cfg: SpaceConfigSnapshot): boolean {
  return Boolean(cfg.activeCardId && cfg.cardParseable && cfg.worldbookConfirmed && cfg.eventConfirmed);
}
