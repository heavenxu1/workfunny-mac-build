import { A2uiEvalError, evaluateA2uiValue } from './evaluator.ts'
import type {
  A2uiBuiltinComponentType,
  A2uiComponentNode,
  A2uiParseResult,
  A2uiResolvedNode,
  A2uiSurfacePayload,
  A2uiValidationIssue,
  A2uiValidationMode,
} from './types.ts'

export const MAX_A2UI_TREE_DEPTH = 12

export const ALLOWED_A2UI_COMPONENT_TYPES: ReadonlySet<A2uiBuiltinComponentType> = new Set([
  'Column',
  'Row',
  'Card',
  'Box',
  'Divider',
  'Spacer',
  'Text',
  'Heading',
  'Badge',
  'Code',
  'Markdown',
  'Image',
  'Icon',
  'Button',
  'TextField',
  'Checkbox',
  'Select',
  'Progress',
  'List',
  'KeyValue',
])

const SAFE_RASTER_DATA_URI_RE = /^data:image\/(?:png|jpeg|jpg|webp|gif);base64,[a-z0-9+/=]+$/i
const SAFE_LOCAL_ASSET_RE = /^(?:\/assets\/|assets\/|\.\/assets\/)[a-zA-Z0-9._/-]+\.(?:png|jpe?g|webp|gif)$/i
const FORBIDDEN_PROP_KEYS = new Set(['__proto__', 'constructor', 'prototype'])

export function isSafeA2uiImageUrl(url: unknown): boolean {
  if (typeof url !== 'string') return false
  const trimmed = url.trim()
  if (!trimmed) return false

  const lower = trimmed.toLowerCase()
  if (lower.startsWith('data:image/svg+xml') || lower.includes('svg+xml')) {
    return false
  }
  if (
    lower.startsWith('http://') ||
    lower.startsWith('https://') ||
    lower.startsWith('//') ||
    lower.startsWith('javascript:') ||
    lower.startsWith('vbscript:') ||
    lower.startsWith('file:') ||
    lower.startsWith('blob:')
  ) {
    return false
  }

  if (SAFE_RASTER_DATA_URI_RE.test(trimmed)) {
    return true
  }

  if (SAFE_LOCAL_ASSET_RE.test(trimmed) && !trimmed.includes('..')) {
    return true
  }

  return false
}

function normalizeComponentMap(
  rawComponents: A2uiSurfacePayload['components'] | undefined,
): Map<string, A2uiComponentNode> | null {
  if (!rawComponents) return null
  const map = new Map<string, A2uiComponentNode>()

  if (Array.isArray(rawComponents)) {
    for (const item of rawComponents) {
      if (item && typeof item === 'object' && typeof item.id === 'string' && item.id.trim()) {
        map.set(item.id, item)
      }
    }
    return map
  }

  if (typeof rawComponents === 'object') {
    for (const [key, val] of Object.entries(rawComponents)) {
      if (FORBIDDEN_PROP_KEYS.has(key)) continue
      if (val && typeof val === 'object') {
        const id = typeof val.id === 'string' && val.id.trim() ? val.id : key
        map.set(id, { ...val, id })
      }
    }
    return map
  }

  return null
}

function resolveProps(
  rawProps: Record<string, unknown> | undefined,
  dataModel: Record<string, unknown>,
  componentId: string,
  errors: A2uiValidationIssue[],
): Record<string, unknown> {
  if (!rawProps || typeof rawProps !== 'object') return {}
  const resolved: Record<string, unknown> = {}

  for (const [key, val] of Object.entries(rawProps)) {
    if (FORBIDDEN_PROP_KEYS.has(key)) continue
    if (key.toLowerCase().startsWith('on')) continue

    try {
      resolved[key] = evaluateA2uiValue(val, dataModel)
    } catch (err) {
      if (err instanceof A2uiEvalError) {
        errors.push({ code: err.code, message: err.message, componentId })
      } else {
        errors.push({
          code: 'EXPR_EVAL_ERROR',
          message: err instanceof Error ? err.message : String(err),
          componentId,
        })
      }
    }
  }

  return resolved
}

export interface ParseA2uiOptions {
  mode?: A2uiValidationMode
}

export function parseAndValidateA2uiSurface(
  rawPayload: unknown,
  options: ParseA2uiOptions = {},
): A2uiParseResult {
  const errors: A2uiValidationIssue[] = []
  const warnings: A2uiValidationIssue[] = []

  let payloadObj: unknown = rawPayload
  if (typeof rawPayload === 'string') {
    try {
      payloadObj = JSON.parse(rawPayload)
    } catch {
      return {
        ok: false,
        errors: [{ code: 'A2UI_INVALID_JSON', message: 'A2UI payload is not valid JSON.' }],
      }
    }
  }

  if (!payloadObj || typeof payloadObj !== 'object' || Array.isArray(payloadObj)) {
    return {
      ok: false,
      errors: [{ code: 'A2UI_INVALID_PAYLOAD', message: 'A2UI payload must be a JSON object.' }],
    }
  }

  // Unwrap backend A2uiToolHandler envelope: { ok: true, aiGeneratedBadge, surface: { surfaceId, root, components, ... } }
  const maybeEnvelope = payloadObj as Record<string, unknown>
  if (
    !('rootId' in maybeEnvelope) &&
    !('root' in maybeEnvelope) &&
    maybeEnvelope.surface &&
    typeof maybeEnvelope.surface === 'object' &&
    !Array.isArray(maybeEnvelope.surface)
  ) {
    payloadObj = maybeEnvelope.surface
  }

  const payload = payloadObj as Partial<A2uiSurfacePayload>
  const mode: A2uiValidationMode =
    options.mode ?? (payload.mode === 'Lenient' || payload.mode === 'Strict' ? payload.mode : 'Strict')

  const surfaceId =
    typeof payload.surfaceId === 'string' && payload.surfaceId.trim() ? payload.surfaceId.trim() : 'a2ui-surface'
  const rootId =
    typeof payload.rootId === 'string' && payload.rootId.trim()
      ? payload.rootId.trim()
      : typeof payload.root === 'string' && payload.root.trim()
        ? payload.root.trim()
        : ''

  if (!rootId) {
    return {
      ok: false,
      errors: [{ code: 'A2UI_MISSING_ROOT', message: 'A2UI surface is missing rootId/root.' }],
    }
  }

  const componentMap = normalizeComponentMap(payload.components)
  if (!componentMap || componentMap.size === 0) {
    return {
      ok: false,
      errors: [{ code: 'A2UI_MISSING_COMPONENTS', message: 'A2UI surface has no components.' }],
    }
  }

  if (!componentMap.has(rootId)) {
    return {
      ok: false,
      errors: [{ code: 'A2UI_ROOT_NOT_FOUND', message: `Root component '${rootId}' not found.`, componentId: rootId }],
    }
  }

  const dataModel: Record<string, unknown> =
    payload.dataModel && typeof payload.dataModel === 'object' && !Array.isArray(payload.dataModel)
      ? payload.dataModel
      : payload.data && typeof payload.data === 'object' && !Array.isArray(payload.data)
        ? payload.data
        : {}

  const visiting = new Set<string>()

  const buildNode = (id: string, depth: number): A2uiResolvedNode | null => {
    if (visiting.has(id)) {
      errors.push({
        code: 'A2UI_CYCLE_DETECTED',
        message: `Cyclic component reference detected at '${id}'.`,
        componentId: id,
      })
      return null
    }

    if (depth > MAX_A2UI_TREE_DEPTH) {
      errors.push({
        code: 'A2UI_MAX_DEPTH_EXCEEDED',
        message: `Component tree depth ${depth} exceeds maximum allowed depth of ${MAX_A2UI_TREE_DEPTH}.`,
        componentId: id,
      })
      return null
    }

    const rawNode = componentMap.get(id)
    if (!rawNode) {
      const issue: A2uiValidationIssue = {
        code: 'A2UI_MISSING_COMPONENT',
        message: `Referenced component '${id}' does not exist.`,
        componentId: id,
      }
      if (mode === 'Strict') {
        errors.push(issue)
        return null
      }
      warnings.push(issue)
      return null
    }

    visiting.add(id)

    try {
      const originalType = typeof rawNode.type === 'string' ? rawNode.type.trim() : ''
      const isBuiltin = ALLOWED_A2UI_COMPONENT_TYPES.has(originalType as A2uiBuiltinComponentType)
      let resolvedType: A2uiResolvedNode['type']

      if (isBuiltin) {
        resolvedType = originalType as A2uiBuiltinComponentType
      } else if (mode === 'Strict') {
        errors.push({
          code: 'A2UI_UNKNOWN_COMPONENT',
          message: `Unknown A2UI component type '${originalType}' in Strict mode.`,
          componentId: id,
        })
        return null
      } else {
        warnings.push({
          code: 'A2UI_UNKNOWN_COMPONENT_FALLBACK',
          message: `Unknown A2UI component type '${originalType}' downgraded to Fallback in Lenient mode.`,
          componentId: id,
        })
        resolvedType = 'Fallback'
      }

      const props = resolveProps(rawNode.props, dataModel, id, errors)

      let textStr: string | undefined
      const rawText = rawNode.text ?? rawNode.props?.text
      if (rawText !== undefined) {
        try {
          const evaluated = evaluateA2uiValue(rawText, dataModel)
          textStr = evaluated === null || evaluated === undefined ? '' : String(evaluated)
        } catch (err) {
          if (err instanceof A2uiEvalError) {
            errors.push({ code: err.code, message: err.message, componentId: id })
          } else {
            errors.push({
              code: 'EXPR_EVAL_ERROR',
              message: err instanceof Error ? err.message : String(err),
              componentId: id,
            })
          }
        }
      }

      let visible = true
      if (rawNode.visible !== undefined) {
        try {
          visible = Boolean(evaluateA2uiValue(rawNode.visible, dataModel))
        } catch (err) {
          if (err instanceof A2uiEvalError) {
            errors.push({ code: err.code, message: err.message, componentId: id })
          } else {
            errors.push({
              code: 'EXPR_EVAL_ERROR',
              message: err instanceof Error ? err.message : String(err),
              componentId: id,
            })
          }
        }
      }

      if (resolvedType === 'Image') {
        const src = props.src ?? props.url
        if (!isSafeA2uiImageUrl(src)) {
          errors.push({
            code: 'A2UI_UNSAFE_MEDIA_URL',
            message: `Unsafe or disallowed Image URL rejected for component '${id}'.`,
            componentId: id,
          })
          delete props.src
          delete props.url
        } else {
          props.src = String(src).trim()
        }
      }

      const childIds: string[] = []
      if (typeof rawNode.child === 'string' && rawNode.child.trim()) {
        childIds.push(rawNode.child.trim())
      }
      if (Array.isArray(rawNode.children)) {
        for (const c of rawNode.children) {
          if (typeof c === 'string' && c.trim()) {
            childIds.push(c.trim())
          }
        }
      }

      const children: A2uiResolvedNode[] = []
      for (const childId of childIds) {
        const childNode = buildNode(childId, depth + 1)
        if (childNode) {
          children.push(childNode)
        }
      }

      return {
        id,
        type: resolvedType,
        originalType,
        props,
        text: textStr,
        visible,
        children,
        depth,
      }
    } finally {
      visiting.delete(id)
    }
  }

  const rootNode = buildNode(rootId, 1)
  if (!rootNode || errors.length > 0) {
    return {
      ok: false,
      errors,
    }
  }

  return {
    ok: true,
    surface: {
      version: typeof payload.version === 'string' && payload.version.trim() ? payload.version.trim() : '1.0',
      surfaceId,
      title: typeof payload.title === 'string' ? payload.title : undefined,
      mode,
      root: rootNode,
      dataModel,
      warnings,
    },
    errors: [],
  }
}
