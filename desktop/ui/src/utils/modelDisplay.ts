import type { ModelInfo } from '@/bridge/types'

const BRAND_TOKENS: Record<string, string> = {
  gpt: 'GPT',
  glm: 'GLM',
  qwen: 'Qwen',
  claude: 'Claude',
  gemini: 'Gemini',
  deepseek: 'DeepSeek',
  kimi: 'Kimi',
  doubao: 'Doubao',
  minimax: 'MiniMax',
  o1: 'o1',
  o3: 'o3',
  o4: 'o4',
  r1: 'R1',
  v3: 'V3',
  pro: 'Pro',
  max: 'Max',
  plus: 'Plus',
  flash: 'Flash',
  mini: 'Mini',
  nano: 'Nano',
  lite: 'Lite',
  sonnet: 'Sonnet',
  opus: 'Opus',
  haiku: 'Haiku',
  coder: 'Coder',
  high: 'High',
  medium: 'Medium',
  low: 'Low',
}

/**
 * Formats a model's human-readable label. If `displayName` was explicitly configured in Admin
 * (i.e. differs from the raw lowercase slug `id`), preserves `displayName`; otherwise converts
 * raw gateway channel slugs like `gemini-4-neon-medium` into clean `Gemini 4 Neon · Medium`.
 */
export function formatModelDisplayName(model: Pick<ModelInfo, 'id' | 'displayName'>): string {
  const rawName = (model.displayName || '').trim()
  const rawId = (model.id || '').trim()
  if (rawName && rawName.toLowerCase() !== rawId.toLowerCase() && !/^[a-z0-9._-]+$/.test(rawName)) {
    return rawName
  }
  if (rawName && rawName !== rawId && /[A-Z\u4e00-\u9fa5\s]/.test(rawName)) {
    return rawName
  }

  const source = rawId || rawName
  if (!source) return '智能模型'

  const parts = source.split(/[-_]+/).filter(Boolean)
  if (parts.length === 0) return source

  // Keep version glued to brand for GLM-5.3 / GPT-4o style tokens
  const formatted: string[] = []
  for (let i = 0; i < parts.length; i += 1) {
    const lower = parts[i].toLowerCase()
    const mapped =
      BRAND_TOKENS[lower] ||
      (/^\d+(?:\.\d+)?[a-z]?$/i.test(parts[i])
        ? parts[i]
        : parts[i].charAt(0).toUpperCase() + parts[i].slice(1))

    if (
      i === 1 &&
      (parts[0].toLowerCase() === 'glm' || parts[0].toLowerCase() === 'gpt') &&
      /^\d/.test(parts[1])
    ) {
      formatted[0] = `${formatted[0]}-${mapped}`
    } else {
      formatted.push(mapped)
    }
  }

  if (formatted.length >= 3) {
    const tail = formatted[formatted.length - 1]
    if (tail === 'High' || tail === 'Medium' || tail === 'Low' || tail === 'Orchestrator') {
      return `${formatted.slice(0, -1).join(' ')} · ${tail}`
    }
  }
  return formatted.join(' ')
}

export function inferModelCapabilityTag(model: Pick<ModelInfo, 'id' | 'displayName'>): string {
  const tokens = `${model.id} ${model.displayName || ''}`
    .toLowerCase()
    .split(/[-_.\s/]+/)
    .filter(Boolean)
  const hasAny = (candidates: string[]) => candidates.some((c) => tokens.includes(c))

  if (hasAny(['reasoner', 'thinking', 'r1', 'o1', 'o3', 'o4', 'high', 'medium', 'neon'])) {
    return '深度思考'
  }
  if (hasAny(['flash', 'mini', 'lite', 'haiku', 'fast', 'turbo', 'nano'])) {
    return '极速响应'
  }
  if (hasAny(['opus', 'pro', 'max', 'orchestrator', 'sonnet'])) {
    return '旗舰全能'
  }
  return '均衡主力'
}

export function pickRecommendedModelId(models: ModelInfo[], fallbackId = 'glm-5.3-high'): string {
  const accessible = models.filter((m) => m.accessible !== false)
  if (accessible.length === 0) {
    return models[0]?.id || fallbackId
  }
  return accessible[0].id
}
