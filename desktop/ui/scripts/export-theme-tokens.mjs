import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const __dirname = dirname(fileURLToPath(import.meta.url))
export const DEFAULT_THEMES_CSS_PATH = resolve(__dirname, '../src/styles/themes.css')
export const DEFAULT_THEME_TOKENS_OUT_PATH = resolve(__dirname, '../src/styles/theme-tokens.json')

export const REQUIRED_THEME_IDS = Object.freeze([
  'warm-jade',
  'apple-glacier',
  'obsidian-jade',
  'quiet-luxury',
  'velvet-gold',
  'antigravity-dark',
  'tokyo-night',
  'nord-frost',
])

export const REQUIRED_THEME_TOKENS = Object.freeze([
  '--bg-canvas',
  '--bg-sidebar',
  '--bg-right-panel',
  '--bg-surface',
  '--bg-code',
  '--bg-code-header',
  '--text-primary',
  '--text-secondary',
  '--text-muted',
  '--accent',
  '--danger',
  '--border-subtle',
  '--hljs-keyword',
  '--hljs-string',
  '--hljs-number',
  '--hljs-comment',
  '--hljs-function',
  '--hljs-type',
  '--hljs-variable',
  '--hljs-meta',
  '--hljs-addition-bg',
  '--hljs-deletion-bg',
])

function stripCssComments(cssText) {
  let result = ''
  let index = 0
  while (index < cssText.length) {
    if (cssText[index] === '/' && cssText[index + 1] === '*') {
      const end = cssText.indexOf('*/', index + 2)
      if (end === -1) {
        throw new Error('Unclosed CSS comment in themes.css')
      }
      index = end + 2
      continue
    }
    result += cssText[index]
    index += 1
  }
  return result
}

function parseTopLevelRuleBlocks(cssText) {
  const cleanCss = stripCssComments(cssText)
  const blocks = []
  let cursor = 0

  while (cursor < cleanCss.length) {
    const openBrace = cleanCss.indexOf('{', cursor)
    const nextCloseBeforeOpen = cleanCss.indexOf('}', cursor)
    if (nextCloseBeforeOpen !== -1 && (openBrace === -1 || nextCloseBeforeOpen < openBrace)) {
      throw new Error('Unexpected closing brace "}" in themes.css')
    }
    if (openBrace === -1) {
      const trailing = cleanCss.slice(cursor).trim()
      if (trailing.length > 0) {
        throw new Error(`Unparseable trailing CSS outside block: ${trailing.slice(0, 60)}`)
      }
      break
    }

    const selector = cleanCss.slice(cursor, openBrace).trim()
    if (!selector) {
      throw new Error('Empty CSS selector before "{"')
    }

    // Verify balanced single-level block (no nested unclosed braces inside theme rules)
    let depth = 1
    let scan = openBrace + 1
    while (scan < cleanCss.length && depth > 0) {
      if (cleanCss[scan] === '{') depth += 1
      else if (cleanCss[scan] === '}') depth -= 1
      scan += 1
    }
    if (depth !== 0) {
      throw new Error(`Unclosed CSS block for selector "${selector}"`)
    }

    const body = cleanCss.slice(openBrace + 1, scan - 1)
    if (body.includes('{')) {
      throw new Error(`Unexpected nested "{" inside CSS block for "${selector}"`)
    }

    blocks.push({ selector, body })
    cursor = scan
  }

  return blocks
}

function extractThemeIdsFromSelector(selector) {
  const matches = [...selector.matchAll(/html\[data-theme\s*=\s*(['"])([a-z0-9-]+)\1\]/gi)]
  return matches.map((m) => m[2])
}

function parseDeclarations(body, themeId) {
  const declarations = body.split(';')
  let colorScheme = null
  const tokens = {}

  for (const rawDecl of declarations) {
    const decl = rawDecl.trim()
    if (!decl) continue

    const colonIndex = decl.indexOf(':')
    if (colonIndex <= 0) {
      throw new Error(`Unparseable CSS declaration in theme "${themeId}": "${decl}"`)
    }

    const prop = decl.slice(0, colonIndex).trim()
    const value = decl.slice(colonIndex + 1).trim()
    if (!prop || !value) {
      throw new Error(`Empty property or value in theme "${themeId}": "${decl}"`)
    }

    if (prop === 'color-scheme') {
      if (value !== 'light' && value !== 'dark') {
        throw new Error(`Invalid color-scheme "${value}" in theme "${themeId}" (expected "light" or "dark")`)
      }
      colorScheme = value
    } else if (prop.startsWith('--')) {
      tokens[prop] = value
    }
  }

  return { colorScheme, tokens }
}

export function parseThemesCss(cssText) {
  if (typeof cssText !== 'string' || !cssText.trim()) {
    throw new Error('themes.css content is empty or not a string')
  }

  const blocks = parseTopLevelRuleBlocks(cssText)
  const parsedThemes = {}

  for (const block of blocks) {
    const themeIds = extractThemeIdsFromSelector(block.selector)
    if (themeIds.length === 0) continue

    for (const themeId of themeIds) {
      const { colorScheme, tokens } = parseDeclarations(block.body, themeId)
      if (!colorScheme) {
        throw new Error(`Theme "${themeId}" is missing required "color-scheme" declaration`)
      }

      for (const requiredToken of REQUIRED_THEME_TOKENS) {
        if (!tokens[requiredToken] || !tokens[requiredToken].trim()) {
          throw new Error(`Theme "${themeId}" is missing required token "${requiredToken}"`)
        }
      }

      parsedThemes[themeId] = {
        base: colorScheme === 'dark' ? 'vs-dark' : 'vs',
        colorScheme,
        tokens,
      }
    }
  }

  for (const requiredTheme of REQUIRED_THEME_IDS) {
    if (!parsedThemes[requiredTheme]) {
      throw new Error(`Missing required theme "${requiredTheme}" in themes.css`)
    }
  }

  // Emit themes in canonical REQUIRED_THEME_IDS order first, followed by any extra themes
  const orderedThemes = {}
  for (const id of REQUIRED_THEME_IDS) {
    orderedThemes[id] = parsedThemes[id]
  }
  for (const [id, data] of Object.entries(parsedThemes)) {
    if (!(id in orderedThemes)) {
      orderedThemes[id] = data
    }
  }

  return {
    schemaVersion: 1,
    themes: orderedThemes,
  }
}

export function exportThemeTokens(options = {}) {
  const cssPath = options.cssPath ?? DEFAULT_THEMES_CSS_PATH
  const outPath = options.outPath ?? DEFAULT_THEME_TOKENS_OUT_PATH

  const cssText = readFileSync(cssPath, 'utf8')
  const payload = parseThemesCss(cssText)
  const jsonText = `${JSON.stringify(payload, null, 2)}\n`

  mkdirSync(dirname(outPath), { recursive: true })
  writeFileSync(outPath, jsonText, 'utf8')
  return payload
}

function isExecutedDirectly() {
  const entry = process.argv[1]
  if (!entry) return false
  return import.meta.url === pathToFileURL(resolve(entry)).href
}

if (isExecutedDirectly()) {
  try {
    const payload = exportThemeTokens()
    const themeSummary = Object.entries(payload.themes)
      .map(([id, theme]) => `${id}(${theme.colorScheme}, ${Object.keys(theme.tokens).length} tokens)`)
      .join(', ')
    console.log(`[export-theme-tokens] Generated theme-tokens.json: ${themeSummary}`)
  } catch (err) {
    console.error(`[export-theme-tokens] Failed: ${err instanceof Error ? err.message : String(err)}`)
    process.exit(1)
  }
}
