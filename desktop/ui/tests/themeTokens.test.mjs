import test from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { JSDOM } from 'jsdom'
import {
  DEFAULT_THEME_TOKENS_OUT_PATH,
  DEFAULT_THEMES_CSS_PATH,
  REQUIRED_THEME_IDS,
  REQUIRED_THEME_TOKENS,
  exportThemeTokens,
  parseThemesCss,
} from '../scripts/export-theme-tokens.mjs'
import {
  THEME_IDS,
  buildMonacoThemeData,
  cssColorToHex,
  observeThemeChanges,
  registerAndApplyMonacoTheme,
} from '../src/utils/monacoThemeBridge.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))

function countCssCustomPropertiesInBlock(cssText, themeId) {
  const escapedId = themeId.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const match = cssText.match(new RegExp(`html\\[data-theme='${escapedId}'\\]\\s*\\{([\\s\\S]*?)\\}`))
  assert.ok(match, `Expected themes.css to contain selector for ${themeId}`)
  const decls = match[1]
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .split(';')
    .map((s) => s.trim())
    .filter(Boolean)
  const props = new Map()
  for (const decl of decls) {
    const idx = decl.indexOf(':')
    const key = decl.slice(0, idx).trim()
    const val = decl.slice(idx + 1).trim()
    if (key.startsWith('--')) {
      props.set(key, val)
    }
  }
  return props
}

test('Positive: export-theme-tokens.mjs parses themes.css and matches committed theme-tokens.json exactly', () => {
  const cssText = readFileSync(DEFAULT_THEMES_CSS_PATH, 'utf8')
  const parsed = parseThemesCss(cssText)
  const committed = JSON.parse(readFileSync(DEFAULT_THEME_TOKENS_OUT_PATH, 'utf8'))

  assert.equal(parsed.schemaVersion, 1)
  assert.deepEqual(Object.keys(parsed.themes), [...REQUIRED_THEME_IDS])
  assert.deepEqual(parsed, committed)

  assert.equal(committed.themes['warm-jade'].base, 'vs')
  assert.equal(committed.themes['warm-jade'].colorScheme, 'light')
  assert.equal(committed.themes['apple-glacier'].base, 'vs')
  assert.equal(committed.themes['apple-glacier'].colorScheme, 'light')
  assert.equal(committed.themes['obsidian-jade'].base, 'vs-dark')
  assert.equal(committed.themes['obsidian-jade'].colorScheme, 'dark')
  assert.equal(committed.themes['quiet-luxury'].base, 'vs')
  assert.equal(committed.themes['quiet-luxury'].colorScheme, 'light')
  assert.equal(committed.themes['velvet-gold'].base, 'vs-dark')
  assert.equal(committed.themes['velvet-gold'].colorScheme, 'dark')
  assert.equal(committed.themes['antigravity-dark'].base, 'vs-dark')
  assert.equal(committed.themes['antigravity-dark'].colorScheme, 'dark')
  assert.equal(committed.themes['tokyo-night'].base, 'vs-dark')
  assert.equal(committed.themes['tokyo-night'].colorScheme, 'dark')
  assert.equal(committed.themes['nord-frost'].base, 'vs')
  assert.equal(committed.themes['nord-frost'].colorScheme, 'light')

  for (const themeId of REQUIRED_THEME_IDS) {
    const expectedProps = countCssCustomPropertiesInBlock(cssText, themeId)
    const exportedTokens = committed.themes[themeId].tokens
    assert.equal(
      Object.keys(exportedTokens).length,
      expectedProps.size,
      `${themeId} token count must match themes.css`,
    )
    for (const [key, val] of expectedProps.entries()) {
      assert.equal(exportedTokens[key], val, `${themeId} ${key} mismatch`)
    }
    for (const requiredToken of REQUIRED_THEME_TOKENS) {
      assert.ok(exportedTokens[requiredToken], `${themeId} missing required token ${requiredToken}`)
    }
  }

  // Verify exportThemeTokens writes deterministic JSON to disk
  const tempDir = mkdtempSync(join(tmpdir(), 'wf-theme-export-'))
  try {
    const tempOut = join(tempDir, 'theme-tokens.json')
    const written = exportThemeTokens({ cssPath: DEFAULT_THEMES_CSS_PATH, outPath: tempOut })
    const rawOut = readFileSync(tempOut, 'utf8')
    assert.deepEqual(JSON.parse(rawOut), written)
    assert.deepEqual(written, committed)
  } finally {
    rmSync(tempDir, { recursive: true, force: true })
  }
})

test('Positive: buildMonacoThemeData emits valid hex chrome colors and hljs token rules across all 8 themes', () => {
  assert.deepEqual([...THEME_IDS], ['warm-jade', 'apple-glacier', 'obsidian-jade', 'quiet-luxury', 'velvet-gold', 'antigravity-dark', 'tokyo-night', 'nord-frost'])

  const warmJade = buildMonacoThemeData('warm-jade')
  assert.equal(warmJade.base, 'vs')
  assert.equal(warmJade.inherit, true)
  assert.equal(warmJade.colors['editor.background'], '#f4f1ea')
  assert.equal(warmJade.colors['editor.foreground'], '#181a18')
  assert.equal(warmJade.colors['editorCursor.foreground'], '#1b4d3e')
  assert.equal(warmJade.colors['editor.selectionBackground'], '#1b4d3e42')
  assert.equal(warmJade.colors['diffEditor.insertedTextBackground'], '#1b4d3e21')
  assert.equal(warmJade.colors['diffEditor.removedTextBackground'], '#d143431f')

  const appleGlacier = buildMonacoThemeData('apple-glacier')
  assert.equal(appleGlacier.base, 'vs')
  assert.equal(appleGlacier.colors['editor.background'], '#f2f5fa')
  assert.equal(appleGlacier.colors['editorCursor.foreground'], '#0071e3')

  const obsidianJade = buildMonacoThemeData('obsidian-jade')
  assert.equal(obsidianJade.base, 'vs-dark')
  assert.equal(obsidianJade.colors['editor.background'], '#0b0f14')
  assert.equal(obsidianJade.colors['editor.foreground'], '#e6edf3')
  assert.equal(obsidianJade.colors['editorCursor.foreground'], '#2dd4bf')
  assert.equal(obsidianJade.colors['diffEditor.insertedTextBackground'], '#2dd4bf29')

  const quietLuxury = buildMonacoThemeData('quiet-luxury')
  assert.equal(quietLuxury.base, 'vs')
  assert.equal(quietLuxury.colors['editor.background'], '#f4f1ea')
  assert.equal(quietLuxury.colors['editor.foreground'], '#1f1d1a')
  assert.equal(quietLuxury.colors['editorCursor.foreground'], '#c2633a')

  const velvetGold = buildMonacoThemeData('velvet-gold')
  assert.equal(velvetGold.base, 'vs-dark')
  assert.equal(velvetGold.colors['editor.background'], '#0c0d10')
  assert.equal(velvetGold.colors['editor.foreground'], '#f2efe9')
  assert.equal(velvetGold.colors['editorCursor.foreground'], '#e0a96d')

  const antigravityDark = buildMonacoThemeData('antigravity-dark')
  assert.equal(antigravityDark.base, 'vs-dark')
  assert.equal(antigravityDark.colors['editor.background'], '#0d0e11')
  assert.equal(antigravityDark.colors['editor.foreground'], '#f1f3f6')
  assert.equal(antigravityDark.colors['editorCursor.foreground'], '#4f8ff7')

  const tokyoNight = buildMonacoThemeData('tokyo-night')
  assert.equal(tokyoNight.base, 'vs-dark')
  assert.equal(tokyoNight.colors['editor.background'], '#13141c')
  assert.equal(tokyoNight.colors['editor.foreground'], '#c8d3f5')
  assert.equal(tokyoNight.colors['editorCursor.foreground'], '#7aa2f7')

  const nordFrost = buildMonacoThemeData('nord-frost')
  assert.equal(nordFrost.base, 'vs')
  assert.equal(nordFrost.colors['editor.background'], '#f1f5f9')
  assert.equal(nordFrost.colors['editor.foreground'], '#1e293b')
  assert.equal(nordFrost.colors['editorCursor.foreground'], '#5e81ac')

  const hexPattern = /^#[0-9a-f]{6}(?:[0-9a-f]{2})?$/
  for (const themeId of THEME_IDS) {
    const data = buildMonacoThemeData(themeId)
    for (const [colorKey, hex] of Object.entries(data.colors)) {
      assert.match(hex, hexPattern, `${themeId} color ${colorKey} invalid hex: ${hex}`)
    }
    const ruleMap = new Map(data.rules.map((r) => [r.token, r]))
    for (const tokenName of ['comment', 'keyword', 'string', 'number', 'type', 'function', 'variable', 'meta']) {
      const rule = ruleMap.get(tokenName)
      assert.ok(rule, `${themeId} missing token rule "${tokenName}"`)
      assert.match(rule.foreground ?? '', hexPattern, `${themeId} rule ${tokenName} invalid hex`)
    }
  }
})

test('Positive: buildMonacoThemeData applies runtime readCssVar overrides and converts rgba() to #rrggbbaa', () => {
  const custom = buildMonacoThemeData('obsidian-jade', (tokenName) => {
    if (tokenName === '--bg-code') return 'rgb(18, 24, 38)'
    if (tokenName === '--accent-ring') return 'rgba(255, 0, 128, 0.5)'
    if (tokenName === '--hljs-keyword') return '#ABC'
    if (tokenName === '--text-primary') return 'invalid-css-value'
    return null
  })

  assert.equal(custom.base, 'vs-dark')
  assert.equal(custom.colors['editor.background'], '#121826')
  assert.equal(custom.colors['editor.selectionBackground'], '#ff008080')
  // Invalid runtime value falls back cleanly to theme-tokens.json
  assert.equal(custom.colors['editor.foreground'], '#e6edf3')
  const keywordRule = custom.rules.find((r) => r.token === 'keyword')
  assert.equal(keywordRule?.foreground, '#aabbcc')
})

test('Positive: registerAndApplyMonacoTheme & observeThemeChanges integrate cleanly with DOM data-theme', async () => {
  const dom = new JSDOM('<!doctype html><html data-theme="warm-jade"><body></body></html>')
  const prevDoc = globalThis.document
  const prevGetComputedStyle = globalThis.getComputedStyle
  const prevMutationObserver = globalThis.MutationObserver

  globalThis.document = dom.window.document
  globalThis.getComputedStyle = dom.window.getComputedStyle.bind(dom.window)
  globalThis.MutationObserver = dom.window.MutationObserver

  try {
    dom.window.document.documentElement.style.setProperty('--bg-code', 'rgb(240, 244, 242)')
    const calls = []
    const fakeMonaco = {
      editor: {
        defineTheme(name, data) {
          calls.push({ op: 'defineTheme', name, data })
        },
        setTheme(name) {
          calls.push({ op: 'setTheme', name })
        },
      },
    }

    const applied = registerAndApplyMonacoTheme(fakeMonaco, 'warm-jade')
    assert.equal(applied.colors['editor.background'], '#f0f4f2')
    assert.equal(calls.length, 2)
    assert.equal(calls[0].op, 'defineTheme')
    assert.equal(calls[0].name, 'warm-jade')
    assert.equal(calls[1].op, 'setTheme')
    assert.equal(calls[1].name, 'warm-jade')

    const observed = []
    const stop = observeThemeChanges((nextTheme) => observed.push(nextTheme))
    dom.window.document.documentElement.setAttribute('data-theme', 'obsidian-jade')
    await new Promise((resolveTick) => setTimeout(resolveTick, 10))
    assert.deepEqual(observed, ['obsidian-jade'])

    stop()
    dom.window.document.documentElement.setAttribute('data-theme', 'apple-glacier')
    await new Promise((resolveTick) => setTimeout(resolveTick, 10))
    assert.deepEqual(observed, ['obsidian-jade'])
  } finally {
    globalThis.document = prevDoc
    globalThis.getComputedStyle = prevGetComputedStyle
    globalThis.MutationObserver = prevMutationObserver
  }
})

test('Negative counter-example 1: exporter throws on missing required theme or missing --accent token', () => {
  const realCss = readFileSync(DEFAULT_THEMES_CSS_PATH, 'utf8')

  const missingObsidian = realCss.replace("html[data-theme='obsidian-jade']", "html[data-theme='other-dark']")
  assert.throws(() => parseThemesCss(missingObsidian), /Missing required theme "obsidian-jade"/)

  const missingAccent = realCss.replace('--accent: #0071e3;', '')
  assert.throws(() => parseThemesCss(missingAccent), /missing required token "--accent"/)

  const missingScheme = realCss.replace('color-scheme: dark;', '')
  assert.throws(() => parseThemesCss(missingScheme), /missing required "color-scheme"/)

  const unclosedBrace = `${realCss}\nhtml[data-theme='broken'] { --accent: #fff;`
  assert.throws(() => parseThemesCss(unclosedBrace), /Unclosed CSS block/)

  const badDeclaration = realCss.replace('--accent: #1b4d3e;', '--accent #1b4d3e;')
  assert.throws(() => parseThemesCss(badDeclaration), /Unparseable CSS declaration/)
})

test('Negative counter-example 2: cssColorToHex safely rejects invalid/malformed CSS strings without throwing', () => {
  const malformedInputs = [
    '',
    '   ',
    'not-a-color',
    '#12',
    '#12345',
    '#1234567',
    '#123456789',
    '#gggggg',
    'rgb(1, 2)',
    'rgba(1, 2, 3, nope)',
    'rgba(1, 2, 3, 0.5, 9)',
    'rgb(10 20)',
    'rgb(10 20 30 / )',
    'var(--accent)',
    'javascript:alert(1)',
    'url(https://evil.test/x.png)',
  ]

  for (const input of malformedInputs) {
    const result = cssColorToHex(input)
    assert.equal(result, null, `Expected null for malformed color "${input}", got ${result}`)
  }

  // Also test null/undefined at runtime safely
  assert.equal(cssColorToHex(/** @type {any} */ (null)), null)
  assert.equal(cssColorToHex(/** @type {any} */ (undefined)), null)

  assert.throws(() => buildMonacoThemeData(/** @type {any} */ ('unknown-theme')), /Unsupported Monaco theme id/)
})
