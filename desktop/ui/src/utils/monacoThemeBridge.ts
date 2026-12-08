import type { editor } from 'monaco-editor'
import type { ThemeId } from '../bridge/types.ts'

export const THEME_IDS = [
  'warm-jade',
  'apple-glacier',
  'obsidian-jade',
  'quiet-luxury',
  'velvet-gold',
  'antigravity-dark',
  'tokyo-night',
  'nord-frost',
] as const

export interface ThemeTokensEntry {
  base: 'vs' | 'vs-dark'
  colorScheme: 'light' | 'dark'
  tokens: Record<string, string>
}

export interface ThemeTokensDocument {
  schemaVersion: number
  themes: Record<ThemeId, ThemeTokensEntry>
}

export type CssVarReader = (tokenName: string) => string | null | undefined

export interface MonacoEditorThemeTarget {
  defineTheme: (themeName: string, themeData: editor.IStandaloneThemeData) => void
  setTheme: (themeName: string) => void
}

export type MonacoThemeApi =
  | MonacoEditorThemeTarget
  | { editor: MonacoEditorThemeTarget }

let cachedThemeTokensDoc: ThemeTokensDocument | null = null

export function isThemeId(value: unknown): value is ThemeId {
  return typeof value === 'string' && (THEME_IDS as readonly string[]).includes(value)
}

function loadBundledThemeTokens(): ThemeTokensDocument {
  if (cachedThemeTokensDoc) {
    return cachedThemeTokensDoc
  }

  // 1. Vite runtime (transformed at build time via import.meta.glob)
  try {
    const globbed = import.meta.glob('../styles/theme-tokens.json', {
      eager: true,
      import: 'default',
    })
    const doc = globbed['../styles/theme-tokens.json'] as ThemeTokensDocument | undefined
    if (doc?.themes) {
      cachedThemeTokensDoc = doc
      return doc
    }
  } catch {
    // Non-Vite runtime (e.g. Node --test) falls through to node:fs
  }

  // 2. Node headless fallback (reads generated theme-tokens.json directly)
  const proc = (
    globalThis as {
      process?: {
        getBuiltinModule?: (
          id: string,
        ) => { readFileSync?: (path: URL, encoding: 'utf8') => string } | undefined
      }
    }
  ).process
  const fs = proc?.getBuiltinModule?.('node:fs')
  if (fs?.readFileSync) {
    const jsonUrl = new URL('../styles/theme-tokens.json', import.meta.url)
    const raw = fs.readFileSync(jsonUrl, 'utf8')
    const parsed = JSON.parse(raw) as ThemeTokensDocument
    if (parsed?.themes) {
      cachedThemeTokensDoc = parsed
      return parsed
    }
  }

  throw new Error('Unable to load theme-tokens.json from Vite bundle or filesystem')
}

export function getThemeTokensDocument(): ThemeTokensDocument {
  return loadBundledThemeTokens()
}

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value))
}

function toHexByte(byteValue: number): string {
  return Math.round(clamp(byteValue, 0, 255)).toString(16).padStart(2, '0')
}

function parseRgbChannel(raw: string): number | null {
  const token = raw.trim()
  if (/^[+-]?(?:\d+\.?\d*|\.\d+)%$/.test(token)) {
    const pct = Number.parseFloat(token.slice(0, -1))
    return Number.isFinite(pct) ? (clamp(pct, 0, 100) / 100) * 255 : null
  }
  if (/^[+-]?(?:\d+\.?\d*|\.\d+)$/.test(token)) {
    const num = Number.parseFloat(token)
    return Number.isFinite(num) ? clamp(num, 0, 255) : null
  }
  return null
}

function parseAlphaChannel(raw: string): number | null {
  const token = raw.trim()
  if (/^[+-]?(?:\d+\.?\d*|\.\d+)%$/.test(token)) {
    const pct = Number.parseFloat(token.slice(0, -1))
    return Number.isFinite(pct) ? clamp(pct / 100, 0, 1) : null
  }
  if (/^[+-]?(?:\d+\.?\d*|\.\d+)$/.test(token)) {
    const num = Number.parseFloat(token)
    return Number.isFinite(num) ? clamp(num, 0, 1) : null
  }
  return null
}

/**
 * Converts CSS hex (#rgb, #rgba, #rrggbb, #rrggbbaa), rgb(...), rgba(...),
 * or 'transparent' into a normalized lowercase Monaco hex color (#rrggbb or #rrggbbaa).
 * Returns null for invalid or malformed CSS strings without throwing.
 */
export function cssColorToHex(value: string): string | null {
  if (typeof value !== 'string') return null
  const raw = value.trim().toLowerCase()
  if (!raw) return null

  if (raw === 'transparent') {
    return '#00000000'
  }

  if (raw.startsWith('#')) {
    const hex = raw.slice(1)
    if (/^[0-9a-f]{3}$/.test(hex)) {
      return `#${hex[0]}${hex[0]}${hex[1]}${hex[1]}${hex[2]}${hex[2]}`
    }
    if (/^[0-9a-f]{4}$/.test(hex)) {
      return `#${hex[0]}${hex[0]}${hex[1]}${hex[1]}${hex[2]}${hex[2]}${hex[3]}${hex[3]}`
    }
    if (/^[0-9a-f]{6}$/.test(hex) || /^[0-9a-f]{8}$/.test(hex)) {
      return `#${hex}`
    }
    return null
  }

  const rgbMatch = raw.match(/^rgba?\((.+)\)$/)
  if (!rgbMatch) {
    return null
  }

  const inner = rgbMatch[1].trim()
  if (!inner) return null

  let channelParts: string[] = []
  let alphaPart: string | null = null

  if (inner.includes(',')) {
    if (inner.includes('/')) return null
    const commaParts = inner.split(',').map((part) => part.trim())
    if (commaParts.length !== 3 && commaParts.length !== 4) return null
    channelParts = commaParts.slice(0, 3)
    alphaPart = commaParts.length === 4 ? commaParts[3] : null
  } else {
    const slashParts = inner.split('/')
    if (slashParts.length > 2) return null
    channelParts = slashParts[0].trim().split(/\s+/).filter(Boolean)
    if (channelParts.length !== 3) return null
    if (slashParts.length === 2) {
      alphaPart = slashParts[1].trim()
      if (!alphaPart) return null
    }
  }

  const r = parseRgbChannel(channelParts[0])
  const g = parseRgbChannel(channelParts[1])
  const b = parseRgbChannel(channelParts[2])
  if (r === null || g === null || b === null) {
    return null
  }

  const rgbHex = `#${toHexByte(r)}${toHexByte(g)}${toHexByte(b)}`
  if (alphaPart === null) {
    return rgbHex
  }

  const alpha = parseAlphaChannel(alphaPart)
  if (alpha === null) {
    return null
  }

  const alphaByte = Math.round(alpha * 255)
  if (alphaByte >= 255) {
    return rgbHex
  }
  return `${rgbHex}${toHexByte(alphaByte)}`
}

function createDomCssVarReader(
  themeId: ThemeId,
  rootElement?: HTMLElement | null,
): CssVarReader | undefined {
  if (typeof document === 'undefined' || typeof getComputedStyle !== 'function') {
    return undefined
  }
  const target = rootElement ?? document.documentElement
  if (!target) {
    return undefined
  }

  // Only read live DOM CSS variables if the DOM element's active data-theme matches themeId
  // (or has no data-theme set on an explicit rootElement in tests).
  const activeAttr = target.getAttribute('data-theme')
  if (activeAttr && activeAttr !== themeId) {
    return undefined
  }
  if (!activeAttr && !rootElement && themeId !== 'warm-jade') {
    return undefined
  }

  const styles = getComputedStyle(target)
  return (tokenName: string) => styles.getPropertyValue(tokenName).trim()
}

export function buildMonacoThemeData(
  themeId: ThemeId,
  readCssVar?: CssVarReader,
): editor.IStandaloneThemeData {
  if (!isThemeId(themeId)) {
    throw new Error(`Unsupported Monaco theme id: "${String(themeId)}"`)
  }

  const doc = loadBundledThemeTokens()
  const themeEntry = doc.themes[themeId]
  if (!themeEntry) {
    throw new Error(`Theme "${themeId}" not found in theme-tokens.json`)
  }

  const activeReader = readCssVar ?? createDomCssVarReader(themeId)

  const readHex = (tokenName: string): string | undefined => {
    if (activeReader) {
      const runtimeRaw = activeReader(tokenName)
      if (runtimeRaw) {
        const parsedRuntime = cssColorToHex(runtimeRaw)
        if (parsedRuntime) {
          return parsedRuntime
        }
      }
    }

    const fallbackRaw = themeEntry.tokens[tokenName]
    if (!fallbackRaw) return undefined
    return cssColorToHex(fallbackRaw) ?? undefined
  }

  const colors: editor.IColors = {}
  const colorMap: Array<[string, string]> = [
    ['editor.background', '--bg-code'],
    ['editor.foreground', '--text-primary'],
    ['editorCursor.foreground', '--accent'],
    ['editor.lineHighlightBackground', '--bg-surface-hover'],
    ['editor.lineHighlightBorder', '--border-subtle'],
    ['editor.selectionBackground', '--accent-ring'],
    ['editor.inactiveSelectionBackground', '--accent-soft'],
    ['editor.selectionHighlightBackground', '--accent-soft'],
    ['editor.findMatchBackground', '--accent-ring'],
    ['editor.findMatchHighlightBackground', '--accent-soft'],
    ['editorLineNumber.foreground', '--text-muted'],
    ['editorLineNumber.activeForeground', '--text-primary'],
    ['editorGutter.background', '--bg-code'],
    ['editorGutter.addedBackground', '--accent'],
    ['editorGutter.deletedBackground', '--danger'],
    ['editorGutter.modifiedBackground', '--hljs-function'],
    ['editorIndentGuide.background1', '--border-subtle'],
    ['editorIndentGuide.activeBackground1', '--border-strong'],
    ['editorWidget.background', '--bg-surface'],
    ['editorWidget.border', '--border-strong'],
    ['editorSuggestWidget.background', '--bg-surface'],
    ['editorSuggestWidget.border', '--border-strong'],
    ['editorSuggestWidget.selectedBackground', '--bg-surface-active'],
    ['editorHoverWidget.background', '--bg-surface'],
    ['editorHoverWidget.border', '--border-strong'],
    ['input.background', '--bg-surface'],
    ['input.border', '--border-strong'],
    ['input.foreground', '--text-primary'],
    ['focusBorder', '--accent'],
    ['scrollbarSlider.background', '--border-subtle'],
    ['scrollbarSlider.hoverBackground', '--border-strong'],
    ['scrollbarSlider.activeBackground', '--text-muted'],
    ['diffEditor.insertedTextBackground', '--hljs-addition-bg'],
    ['diffEditor.removedTextBackground', '--hljs-deletion-bg'],
    ['diffEditor.insertedLineBackground', '--hljs-addition-bg'],
    ['diffEditor.removedLineBackground', '--hljs-deletion-bg'],
    ['diffEditorGutter.insertedLineBackground', '--hljs-addition-bg'],
    ['diffEditorGutter.removedLineBackground', '--hljs-deletion-bg'],
  ]

  for (const [monacoColorKey, cssVarName] of colorMap) {
    const hex = readHex(cssVarName)
    if (hex) {
      colors[monacoColorKey] = hex
    }
  }

  const rules: editor.ITokenThemeRule[] = []
  const pushRule = (token: string, cssVarName: string, fontStyle?: string): void => {
    const foreground = readHex(cssVarName)
    if (!foreground) return
    const rule: editor.ITokenThemeRule = { token, foreground }
    if (fontStyle) {
      rule.fontStyle = fontStyle
    }
    rules.push(rule)
  }

  const baseForeground = readHex('--text-primary')
  const baseBackground = readHex('--bg-code')
  if (baseForeground || baseBackground) {
    const baseRule: editor.ITokenThemeRule = { token: '' }
    if (baseForeground) baseRule.foreground = baseForeground
    if (baseBackground) baseRule.background = baseBackground
    rules.push(baseRule)
  }

  pushRule('comment', '--hljs-comment', 'italic')
  pushRule('comment.doc', '--hljs-meta', 'italic')
  pushRule('keyword', '--hljs-keyword')
  pushRule('keyword.flow', '--hljs-keyword')
  pushRule('keyword.json', '--hljs-keyword')
  pushRule('storage', '--hljs-keyword')
  pushRule('string', '--hljs-string')
  pushRule('string.key.json', '--hljs-function')
  pushRule('string.value.json', '--hljs-string')
  pushRule('regexp', '--hljs-string')
  pushRule('number', '--hljs-number')
  pushRule('constant', '--hljs-number')
  pushRule('type', '--hljs-type')
  pushRule('type.identifier', '--hljs-type')
  pushRule('class', '--hljs-type')
  pushRule('function', '--hljs-function')
  pushRule('identifier.function', '--hljs-function')
  pushRule('tag', '--hljs-function')
  pushRule('attribute.name', '--hljs-function')
  pushRule('attribute.value', '--hljs-string')
  pushRule('variable', '--hljs-variable')
  pushRule('variable.parameter', '--hljs-variable')
  pushRule('variable.predefined', '--hljs-variable')
  pushRule('key', '--hljs-variable')
  pushRule('meta', '--hljs-meta')
  pushRule('metatag', '--hljs-meta')
  pushRule('annotation', '--hljs-meta')
  pushRule('delimiter', '--text-secondary')
  pushRule('operator', '--text-secondary')
  pushRule('invalid', '--danger')

  return {
    base: themeEntry.base,
    inherit: true,
    rules,
    colors,
  }
}

function resolveMonacoEditorTarget(monacoApi: MonacoThemeApi): MonacoEditorThemeTarget {
  if ('editor' in monacoApi && monacoApi.editor) {
    return monacoApi.editor
  }
  return monacoApi as MonacoEditorThemeTarget
}

export function registerAndApplyMonacoTheme(
  monacoApi: MonacoThemeApi,
  themeId: ThemeId,
  rootElement?: HTMLElement | null,
): editor.IStandaloneThemeData {
  const reader = createDomCssVarReader(themeId, rootElement)
  const themeData = buildMonacoThemeData(themeId, reader)
  const target = resolveMonacoEditorTarget(monacoApi)
  target.defineTheme(themeId, themeData)
  target.setTheme(themeId)
  return themeData
}

export function observeThemeChanges(
  onThemeChange: (themeId: ThemeId) => void,
  rootElement?: HTMLElement | null,
): () => void {
  const target =
    rootElement ?? (typeof document !== 'undefined' ? document.documentElement : null)
  if (!target || typeof MutationObserver === 'undefined') {
    return () => {}
  }

  const readCurrentTheme = (): ThemeId | null => {
    const rawAttr = target.getAttribute('data-theme')
    if (!rawAttr) return 'warm-jade'
    return isThemeId(rawAttr) ? rawAttr : null
  }

  let lastTheme = readCurrentTheme()

  const observer = new MutationObserver(() => {
    const nextTheme = readCurrentTheme()
    if (!nextTheme || nextTheme === lastTheme) {
      return
    }
    lastTheme = nextTheme
    onThemeChange(nextTheme)
  })

  observer.observe(target, {
    attributes: true,
    attributeFilter: ['data-theme'],
  })

  return () => {
    observer.disconnect()
  }
}
