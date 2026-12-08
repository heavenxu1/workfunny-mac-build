/**
 * Single-Primary Routing Rule for Monaco built-in language workers vs backend LSP.
 *
 * - Default (no active backend LSP for TS/JS): sets `noSemanticValidation: true` and
 *   `noSyntaxValidation: false` so files without disk `node_modules` resolution never
 *   flood fake `Cannot find module` red squiggles, while keeping syntax validation +
 *   editor word-based completions active.
 * - When a language HAS an active backend LSP: disables Monaco's built-in diagnostics,
 *   completions, hover, definitions, references, etc. for that language so there are
 *   zero duplicate completion items or conflicting squiggles.
 */

export interface TypeScriptDiagnosticsOptionsLike {
  noSemanticValidation?: boolean
  noSyntaxValidation?: boolean
  noSuggestionDiagnostics?: boolean
}

export interface TypeScriptModeConfigurationLike {
  completionItems?: boolean
  hovers?: boolean
  documentSymbols?: boolean
  definitions?: boolean
  references?: boolean
  documentHighlights?: boolean
  rename?: boolean
  diagnostics?: boolean
  documentRangeFormattingEdits?: boolean
  signatureHelp?: boolean
  onTypeFormattingEdits?: boolean
  codeActions?: boolean
  inlayHints?: boolean
}

export interface TypeScriptDefaultsLike {
  setDiagnosticsOptions?: (options: TypeScriptDiagnosticsOptionsLike) => void
  setModeConfiguration?: (modeConfiguration: TypeScriptModeConfigurationLike) => void
}

export interface TypeScriptNamespaceLike {
  typescriptDefaults?: TypeScriptDefaultsLike
  javascriptDefaults?: TypeScriptDefaultsLike
}

export interface CssDefaultsLike {
  setOptions?: (options: { validate?: boolean }) => void
  setModeConfiguration?: (modeConfiguration: Record<string, boolean>) => void
}

export interface CssNamespaceLike {
  cssDefaults?: CssDefaultsLike
  scssDefaults?: CssDefaultsLike
  lessDefaults?: CssDefaultsLike
}

export interface HtmlDefaultsLike {
  setModeConfiguration?: (modeConfiguration: Record<string, boolean>) => void
}

export interface HtmlNamespaceLike {
  htmlDefaults?: HtmlDefaultsLike
  handlebarDefaults?: HtmlDefaultsLike
  razorDefaults?: HtmlDefaultsLike
}

export interface JsonDefaultsLike {
  setDiagnosticsOptions?: (options: { validate?: boolean }) => void
  setModeConfiguration?: (modeConfiguration: Record<string, boolean>) => void
}

export interface JsonNamespaceLike {
  jsonDefaults?: JsonDefaultsLike
}

export interface MonacoLanguageRoutingApi {
  typescript?: TypeScriptNamespaceLike | { deprecated?: boolean }
  css?: CssNamespaceLike | { deprecated?: boolean }
  html?: HtmlNamespaceLike | { deprecated?: boolean }
  json?: JsonNamespaceLike | { deprecated?: boolean }
  languages?: {
    typescript?: TypeScriptNamespaceLike | { deprecated?: boolean }
    css?: CssNamespaceLike | { deprecated?: boolean }
    html?: HtmlNamespaceLike | { deprecated?: boolean }
    json?: JsonNamespaceLike | { deprecated?: boolean }
  }
}

export interface LanguageRoutingSnapshot {
  typescriptLspActive: boolean
  javascriptLspActive: boolean
  cssLspActive: boolean
  htmlLspActive: boolean
  jsonLspActive: boolean
}

const LANGUAGE_ALIASES: Record<string, string> = {
  ts: 'typescript',
  tsx: 'typescript',
  typescript: 'typescript',
  typescriptreact: 'typescript',
  js: 'javascript',
  jsx: 'javascript',
  javascript: 'javascript',
  javascriptreact: 'javascript',
  jsonc: 'json',
  json: 'json',
  css: 'css',
  scss: 'css',
  less: 'css',
  html: 'html',
  htm: 'html',
  handlebars: 'html',
  razor: 'html',
}

export function normalizeMonacoLanguageId(language: string | null | undefined): string {
  if (!language) return ''
  const trimmed = language.trim().toLowerCase()
  return LANGUAGE_ALIASES[trimmed] ?? trimmed
}

export function normalizeActiveLspLanguages(
  activeLspLanguages?: Iterable<string> | null,
): Set<string> {
  const result = new Set<string>()
  if (!activeLspLanguages) return result
  for (const raw of activeLspLanguages) {
    if (typeof raw !== 'string') continue
    const trimmed = raw.trim().toLowerCase()
    if (!trimmed) continue
    result.add(trimmed)
    const canonical = normalizeMonacoLanguageId(trimmed)
    if (canonical) {
      result.add(canonical)
    }
  }
  return result
}

export function hasActiveLspForLanguage(
  language: string | null | undefined,
  activeLspLanguages?: Iterable<string> | null,
): boolean {
  if (!language || !activeLspLanguages) return false
  const rawLower = language.trim().toLowerCase()
  if (!rawLower) return false
  const normalized = normalizeMonacoLanguageId(rawLower)

  if (activeLspLanguages instanceof Set) {
    if (activeLspLanguages.has(rawLower) || activeLspLanguages.has(normalized)) {
      return true
    }
  }

  const normalizedSet = normalizeActiveLspLanguages(activeLspLanguages)
  return normalizedSet.has(rawLower) || normalizedSet.has(normalized)
}

function isTypeScriptNamespace(
  candidate: unknown,
): candidate is TypeScriptNamespaceLike {
  if (!candidate || typeof candidate !== 'object') return false
  const obj = candidate as TypeScriptNamespaceLike & { deprecated?: boolean }
  if (obj.deprecated === true && !obj.typescriptDefaults && !obj.javascriptDefaults) {
    return false
  }
  return Boolean(obj.typescriptDefaults || obj.javascriptDefaults)
}

function resolveTypeScriptNamespace(
  monacoApi: MonacoLanguageRoutingApi,
): TypeScriptNamespaceLike | null {
  // Monaco 0.58+ exposes top-level `monaco.typescript` while `monaco.languages.typescript`
  // is marked `{ deprecated: true }`. Prefer top-level and fall back safely.
  if (isTypeScriptNamespace(monacoApi.typescript)) {
    return monacoApi.typescript
  }
  if (isTypeScriptNamespace(monacoApi.languages?.typescript)) {
    return monacoApi.languages.typescript
  }
  return null
}

function isCssNamespace(candidate: unknown): candidate is CssNamespaceLike {
  if (!candidate || typeof candidate !== 'object') return false
  const obj = candidate as CssNamespaceLike & { deprecated?: boolean }
  if (obj.deprecated === true && !obj.cssDefaults && !obj.scssDefaults && !obj.lessDefaults) {
    return false
  }
  return Boolean(obj.cssDefaults || obj.scssDefaults || obj.lessDefaults)
}

function isHtmlNamespace(candidate: unknown): candidate is HtmlNamespaceLike {
  if (!candidate || typeof candidate !== 'object') return false
  const obj = candidate as HtmlNamespaceLike & { deprecated?: boolean }
  if (obj.deprecated === true && !obj.htmlDefaults && !obj.handlebarDefaults && !obj.razorDefaults) {
    return false
  }
  return Boolean(obj.htmlDefaults || obj.handlebarDefaults || obj.razorDefaults)
}

function isJsonNamespace(candidate: unknown): candidate is JsonNamespaceLike {
  if (!candidate || typeof candidate !== 'object') return false
  const obj = candidate as JsonNamespaceLike & { deprecated?: boolean }
  if (obj.deprecated === true && !obj.jsonDefaults) {
    return false
  }
  return Boolean(obj.jsonDefaults)
}

function resolveCssNamespace(monacoApi: MonacoLanguageRoutingApi): CssNamespaceLike | null {
  if (isCssNamespace(monacoApi.css)) return monacoApi.css
  if (isCssNamespace(monacoApi.languages?.css)) return monacoApi.languages.css
  return null
}

function resolveHtmlNamespace(monacoApi: MonacoLanguageRoutingApi): HtmlNamespaceLike | null {
  if (isHtmlNamespace(monacoApi.html)) return monacoApi.html
  if (isHtmlNamespace(monacoApi.languages?.html)) return monacoApi.languages.html
  return null
}

function resolveJsonNamespace(monacoApi: MonacoLanguageRoutingApi): JsonNamespaceLike | null {
  if (isJsonNamespace(monacoApi.json)) return monacoApi.json
  if (isJsonNamespace(monacoApi.languages?.json)) return monacoApi.languages.json
  return null
}

function applyTsLikeRouting(
  defaults: TypeScriptDefaultsLike | undefined,
  hasBackendLsp: boolean,
): void {
  if (!defaults) return

  if (hasBackendLsp) {
    defaults.setDiagnosticsOptions?.({
      noSemanticValidation: true,
      noSyntaxValidation: true,
      noSuggestionDiagnostics: true,
    })
    defaults.setModeConfiguration?.({
      completionItems: false,
      hovers: false,
      documentSymbols: false,
      definitions: false,
      references: false,
      documentHighlights: false,
      rename: false,
      diagnostics: false,
      documentRangeFormattingEdits: false,
      signatureHelp: false,
      onTypeFormattingEdits: false,
      codeActions: false,
      inlayHints: false,
    })
    return
  }

  // Syntax-only mode without semantic validation (prevents fake "Cannot find module" squiggles)
  defaults.setDiagnosticsOptions?.({
    noSemanticValidation: true,
    noSyntaxValidation: false,
    noSuggestionDiagnostics: true,
  })
  defaults.setModeConfiguration?.({
    completionItems: false,
    hovers: false,
    documentSymbols: true,
    definitions: false,
    references: false,
    documentHighlights: true,
    rename: false,
    diagnostics: true,
    documentRangeFormattingEdits: true,
    signatureHelp: false,
    onTypeFormattingEdits: true,
    codeActions: false,
    inlayHints: false,
  })
}

function applyCssRouting(
  cssNs: CssNamespaceLike | null,
  hasBackendLsp: boolean,
): void {
  if (!cssNs) return
  const defaultsList = [cssNs.cssDefaults, cssNs.scssDefaults, cssNs.lessDefaults]
  for (const defaults of defaultsList) {
    if (!defaults) continue
    defaults.setOptions?.({ validate: !hasBackendLsp })
    defaults.setModeConfiguration?.({
      completionItems: !hasBackendLsp,
      hovers: !hasBackendLsp,
      documentSymbols: !hasBackendLsp,
      definitions: !hasBackendLsp,
      references: !hasBackendLsp,
      documentHighlights: !hasBackendLsp,
      rename: !hasBackendLsp,
      colors: true,
      foldingRanges: true,
      diagnostics: !hasBackendLsp,
      selectionRanges: !hasBackendLsp,
      documentFormattingEdits: !hasBackendLsp,
      documentRangeFormattingEdits: !hasBackendLsp,
    })
  }
}

function applyHtmlRouting(
  htmlNs: HtmlNamespaceLike | null,
  hasBackendLsp: boolean,
): void {
  if (!htmlNs) return
  const defaultsList = [htmlNs.htmlDefaults, htmlNs.handlebarDefaults, htmlNs.razorDefaults]
  for (const defaults of defaultsList) {
    if (!defaults) continue
    defaults.setModeConfiguration?.({
      completionItems: !hasBackendLsp,
      hovers: !hasBackendLsp,
      documentSymbols: !hasBackendLsp,
      links: !hasBackendLsp,
      documentHighlights: !hasBackendLsp,
      rename: !hasBackendLsp,
      colors: true,
      foldingRanges: true,
      diagnostics: !hasBackendLsp,
      selectionRanges: !hasBackendLsp,
      documentFormattingEdits: !hasBackendLsp,
      documentRangeFormattingEdits: !hasBackendLsp,
    })
  }
}

function applyJsonRouting(
  jsonNs: JsonNamespaceLike | null,
  hasBackendLsp: boolean,
): void {
  const defaults = jsonNs?.jsonDefaults
  if (!defaults) return
  defaults.setDiagnosticsOptions?.({ validate: !hasBackendLsp })
  defaults.setModeConfiguration?.({
    completionItems: !hasBackendLsp,
    hovers: !hasBackendLsp,
    documentSymbols: !hasBackendLsp,
    tokens: true,
    colors: true,
    foldingRanges: true,
    diagnostics: !hasBackendLsp,
    selectionRanges: !hasBackendLsp,
    documentFormattingEdits: !hasBackendLsp,
    documentRangeFormattingEdits: !hasBackendLsp,
  })
}

export function applyMonacoLanguageRouting(
  monacoApi: MonacoLanguageRoutingApi,
  activeLspLanguages?: Iterable<string> | null,
): LanguageRoutingSnapshot {
  const activeSet = normalizeActiveLspLanguages(activeLspLanguages)

  const typescriptLspActive = hasActiveLspForLanguage('typescript', activeSet)
  const javascriptLspActive = hasActiveLspForLanguage('javascript', activeSet)
  const cssLspActive = hasActiveLspForLanguage('css', activeSet)
  const htmlLspActive = hasActiveLspForLanguage('html', activeSet)
  const jsonLspActive = hasActiveLspForLanguage('json', activeSet)

  const tsNs = resolveTypeScriptNamespace(monacoApi)
  if (tsNs) {
    applyTsLikeRouting(tsNs.typescriptDefaults, typescriptLspActive)
    applyTsLikeRouting(tsNs.javascriptDefaults, javascriptLspActive)
  }

  applyCssRouting(resolveCssNamespace(monacoApi), cssLspActive)
  applyHtmlRouting(resolveHtmlNamespace(monacoApi), htmlLspActive)
  applyJsonRouting(resolveJsonNamespace(monacoApi), jsonLspActive)

  return {
    typescriptLspActive,
    javascriptLspActive,
    cssLspActive,
    htmlLspActive,
    jsonLspActive,
  }
}
