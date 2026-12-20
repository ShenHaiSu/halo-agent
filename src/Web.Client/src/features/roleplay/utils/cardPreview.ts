/** 角色卡导入预览结果：只承载摘要，绝不产出卡标识（坏卡不得落到 activeCardId）。 */
export interface CardPreviewResult {
  ok: boolean;
  reason?: string;
  name?: string;
  personalityFields?: Readonly<Record<string, string>>;
}

/** 命中任一字段即视为可识别的角色卡。 */
const RECOGNIZABLE_FIELDS = ['name', 'description', 'personality'] as const;

/** 摘要不透传的字段：名称单独返回，卡标识一律不进入预览结果。 */
const OMITTED_FIELDS = new Set<string>(['name', 'activeCardId']);

/** 解析角色卡原文并产出只读摘要；解析失败只给原因，绝不返回卡标识。 */
export function parseCardPreview(raw: string): CardPreviewResult {
  if (!raw || !raw.trim()) return { ok: false, reason: '角色卡内容为空' };

  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return { ok: false, reason: '角色卡不是合法 JSON' };
  }

  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    return { ok: false, reason: '角色卡根节点不是对象' };
  }

  // v2/v3（chara_card_v2/v3）把字段包在 data 子对象里；v1 扁平卡无 data，仍用根节点。
  const root = parsed as Record<string, unknown>;
  const data = root['data'];
  const card = data && typeof data === 'object' && !Array.isArray(data) ? (data as Record<string, unknown>) : root;
  const recognizable = RECOGNIZABLE_FIELDS.some((field) => typeof card[field] === 'string' && (card[field] as string).trim().length > 0);
  if (!recognizable) return { ok: false, reason: '缺少可识别的角色卡字段' };

  const personalityFields: Record<string, string> = {};
  for (const [key, value] of Object.entries(card)) {
    if (OMITTED_FIELDS.has(key)) continue;
    if (typeof value === 'string') personalityFields[key] = value;
    else if (Array.isArray(value)) personalityFields[key] = JSON.stringify(value);
  }
  const name = typeof card.name === 'string' ? card.name : undefined;
  return { ok: true, name, personalityFields };
}
