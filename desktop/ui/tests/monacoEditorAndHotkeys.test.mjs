import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { registerHooks } from 'node:module'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { JSDOM } from 'jsdom'
import {
  KeyedTaskRunner,
  createLatestAsyncGuard,
} from '../src/utils/asyncGuard.ts'
import {
  applyMonacoLanguageRouting,
  hasActiveLspForLanguage,
  normalizeMonacoLanguageId,
} from '../src/utils/monacoLanguageRouting.ts'
import {
  createContextKeyHotkeyManager,
  isEditorEditingShortcut,
  isTargetInsideMonaco,
  useContextKeyHotkeys,
} from '../src/composables/useContextKeyHotkeys.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiRootDir = resolve(__dirname, '..')
const srcDir = resolve(uiRootDir, 'src')

// Register ?worker stubs so monacoWorkers.ts can be tested directly in Node without Vite
const workerHooks = registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier.endsWith('?worker')) {
      return {
        shortCircuit: true,
        url: `wf-worker-stub://${encodeURIComponent(specifier)}`,
      }
    }
    return nextResolve(specifier, context)
  },
  load(url, context, nextLoad) {
    if (url.startsWith('wf-worker-stub://')) {
      const specifier = decodeURIComponent(url.slice('wf-worker-stub://'.length))
      return {
        shortCircuit: true,
        format: 'module',
        source: `
          export default class StubWorker {
            constructor() {
              this.specifier = ${JSON.stringify(specifier)};
            }
          }
        `,
      }
    }
    return nextLoad(url, context)
  },
})

test.after(() => {
  workerHooks.deregister()
})

function createMockDefaults() {
  const state = {
    diagnosticsOptions: null,
    options: null,
    modeConfiguration: null,
    diagnosticsHistory: [],
    modeHistory: [],
  }
  return {
    state,
    api: {
      setDiagnosticsOptions(opts) {
        state.diagnosticsOptions = { ...opts }
        state.diagnosticsHistory.push(state.diagnosticsOptions)
      },
      setOptions(opts) {
        state.options = { ...opts }
      },
      setModeConfiguration(mode) {
        state.modeConfiguration = { ...mode }
        state.modeHistory.push(state.modeConfiguration)
      },
    },
  }
}

test('monacoLanguageRouting: default TS sets noSemanticValidation=true & noSyntaxValidation=false and supports Monaco 0.58 top-level namespace', () => {
  const ts = createMockDefaults()
  const js = createMockDefaults()
  const css = createMockDefaults()
  const html = createMockDefaults()
  const json = createMockDefaults()

  const monacoMock = {
    typescript: {
      typescriptDefaults: ts.api,
      javascriptDefaults: js.api,
    },
    css: { cssDefaults: css.api },
    html: { htmlDefaults: html.api },
    json: { jsonDefaults: json.api },
    // Simulate Monaco 0.58 deprecated stubs on monaco.languages.*
    languages: {
      typescript: { deprecated: true },
      css: { deprecated: true },
      html: { deprecated: true },
      json: { deprecated: true },
    },
  }

  const snapshot = applyMonacoLanguageRouting(monacoMock, [])
  assert.equal(snapshot.typescriptLspActive, false)
  assert.equal(snapshot.javascriptLspActive, false)

  // Default TS/JS: syntax validation ON, semantic validation OFF (no fake Cannot find module)
  assert.equal(ts.state.diagnosticsOptions.noSemanticValidation, true)
  assert.equal(ts.state.diagnosticsOptions.noSyntaxValidation, false)
  assert.equal(ts.state.modeConfiguration.diagnostics, true)
  assert.equal(ts.state.modeConfiguration.completionItems, false)
  assert.equal(ts.state.modeConfiguration.hovers, false)

  assert.equal(js.state.diagnosticsOptions.noSemanticValidation, true)
  assert.equal(js.state.diagnosticsOptions.noSyntaxValidation, false)
  assert.equal(js.state.modeConfiguration.diagnostics, true)
  assert.equal(js.state.modeConfiguration.completionItems, false)
})

test('monacoLanguageRouting: activating typescript LSP disables conflicting built-in diagnostics/suggestions and switching back restores syntax-only mode', () => {
  const ts = createMockDefaults()
  const js = createMockDefaults()
  const css = createMockDefaults()
  const json = createMockDefaults()

  const monacoMock = {
    typescript: {
      typescriptDefaults: ts.api,
      javascriptDefaults: js.api,
    },
    css: { cssDefaults: css.api },
    json: { jsonDefaults: json.api },
  }

  // Activate TypeScript + CSS backend LSP
  const activeSnap = applyMonacoLanguageRouting(monacoMock, new Set(['typescript', 'css']))
  assert.equal(activeSnap.typescriptLspActive, true)
  assert.equal(activeSnap.javascriptLspActive, false)
  assert.equal(activeSnap.cssLspActive, true)

  // TS built-in diagnostics & semantic providers completely disabled
  assert.equal(ts.state.diagnosticsOptions.noSemanticValidation, true)
  assert.equal(ts.state.diagnosticsOptions.noSyntaxValidation, true)
  assert.equal(ts.state.modeConfiguration.diagnostics, false)
  assert.equal(ts.state.modeConfiguration.completionItems, false)
  assert.equal(ts.state.modeConfiguration.hovers, false)
  assert.equal(ts.state.modeConfiguration.definitions, false)
  assert.equal(ts.state.modeConfiguration.references, false)

  // JS remains syntax-only because only 'typescript' LSP was activated
  assert.equal(js.state.diagnosticsOptions.noSemanticValidation, true)
  assert.equal(js.state.diagnosticsOptions.noSyntaxValidation, false)
  assert.equal(js.state.modeConfiguration.diagnostics, true)

  // CSS built-in diagnostics/completions disabled when CSS LSP is active
  assert.equal(css.state.options.validate, false)
  assert.equal(css.state.modeConfiguration.diagnostics, false)
  assert.equal(css.state.modeConfiguration.completionItems, false)

  // Switch back: deactivate backend LSPs -> restores syntax-only mode for TS and built-in for CSS
  const restoredSnap = applyMonacoLanguageRouting(monacoMock, [])
  assert.equal(restoredSnap.typescriptLspActive, false)
  assert.equal(restoredSnap.cssLspActive, false)
  assert.equal(ts.state.diagnosticsOptions.noSemanticValidation, true)
  assert.equal(ts.state.diagnosticsOptions.noSyntaxValidation, false)
  assert.equal(ts.state.modeConfiguration.diagnostics, true)
  assert.equal(ts.state.modeConfiguration.completionItems, false)
  assert.equal(css.state.options.validate, true)
  assert.equal(css.state.modeConfiguration.diagnostics, true)
})

test('monacoLanguageRouting (Negative): deprecated stubs do not throw and aliases normalize accurately', () => {
  assert.equal(normalizeMonacoLanguageId('TSX'), 'typescript')
  assert.equal(normalizeMonacoLanguageId('typescriptreact'), 'typescript')
  assert.equal(normalizeMonacoLanguageId('jsx'), 'javascript')
  assert.equal(hasActiveLspForLanguage('tsx', ['typescript']), true)
  assert.equal(hasActiveLspForLanguage('typescript', ['python']), false)
  assert.equal(hasActiveLspForLanguage('', ['typescript']), false)

  const deprecatedOnlyMock = {
    languages: {
      typescript: { deprecated: true },
      css: { deprecated: true },
      html: { deprecated: true },
      json: { deprecated: true },
    },
  }
  const snap = applyMonacoLanguageRouting(deprecatedOnlyMock, ['typescript'])
  assert.equal(snap.typescriptLspActive, true)
})

test('monacoWorkers: idempotently configures MonacoEnvironment.getWorker once and routes all 5 worker kinds', async () => {
  const { ensureMonacoWorkersConfigured } = await import('../src/utils/monacoWorkers.ts')
  const fakeTarget = {}

  const first = ensureMonacoWorkersConfigured(fakeTarget)
  const second = ensureMonacoWorkersConfigured(fakeTarget)

  assert.equal(first, true)
  assert.equal(second, false)
  assert.equal(typeof fakeTarget.MonacoEnvironment?.getWorker, 'function')

  const getWorker = fakeTarget.MonacoEnvironment.getWorker
  assert.equal(getWorker('w1', 'json').specifier, 'monaco-editor/esm/vs/language/json/json.worker?worker')
  assert.equal(getWorker('w2', 'css').specifier, 'monaco-editor/esm/vs/language/css/css.worker?worker')
  assert.equal(getWorker('w3', 'scss').specifier, 'monaco-editor/esm/vs/language/css/css.worker?worker')
  assert.equal(getWorker('w4', 'html').specifier, 'monaco-editor/esm/vs/language/html/html.worker?worker')
  assert.equal(getWorker('w5', 'typescript').specifier, 'monaco-editor/esm/vs/language/typescript/ts.worker?worker')
  assert.equal(getWorker('w6', 'javascript').specifier, 'monaco-editor/esm/vs/language/typescript/ts.worker?worker')
  assert.equal(getWorker('w7', 'markdown').specifier, 'monaco-editor/esm/vs/editor/editor.worker?worker')
})

test('useContextKeyHotkeys: registers bubbling listener (capture=false), yields editor shortcuts when editorFocused or inside .monaco-editor, and fires when unfocused', () => {
  const dom = new JSDOM('<!doctype html><html><body><div class="monaco-editor"><textarea class="inputarea"></textarea></div><button id="outside">Outside</button></body></html>')
  const win = dom.window
  const doc = win.document

  const recordedCaptureFlags = []
  const origAdd = win.addEventListener.bind(win)
  const origRemove = win.removeEventListener.bind(win)
  const removedFlags = []

  win.addEventListener = (type, listener, options) => {
    recordedCaptureFlags.push({ type, options })
    return origAdd(type, listener, options)
  }
  win.removeEventListener = (type, listener, options) => {
    removedFlags.push({ type, options })
    return origRemove(type, listener, options)
  }

  const manager = createContextKeyHotkeyManager()
  const detach = manager.attach(win)

  assert.equal(recordedCaptureFlags.length, 1)
  assert.equal(recordedCaptureFlags[0].type, 'keydown')
  assert.equal(recordedCaptureFlags[0].options, false, 'MUST attach in bubbling phase (capture = false)')

  const triggered = []
  manager.registerBinding({
    id: 'wb.quickCommand',
    combo: 'ctrl+k',
    handler: () => triggered.push('ctrl+k'),
  })
  manager.registerBinding({
    id: 'wb.find',
    combo: 'ctrl+f',
    handler: () => triggered.push('ctrl+f'),
  })
  manager.registerBinding({
    id: 'wb.escape',
    combo: 'escape',
    handler: () => triggered.push('escape'),
  })
  manager.registerBinding({
    id: 'wb.undo',
    combo: 'ctrl+z',
    handler: () => triggered.push('ctrl+z'),
  })
  manager.registerBinding({
    id: 'wb.redo',
    combo: 'ctrl+shift+z',
    handler: () => triggered.push('ctrl+shift+z'),
  })

  // 1. Negative counter-example: editorFocused = true -> Ctrl+K, Ctrl+F, Escape, Ctrl+Z, Ctrl+Shift+Z MUST yield to Monaco
  manager.setContextKey('editorFocused', true)
  const outsideEl = doc.getElementById('outside')

  for (const init of [
    { key: 'k', ctrlKey: true },
    { key: 'f', ctrlKey: true },
    { key: 'Escape' },
    { key: 'z', ctrlKey: true },
    { key: 'z', ctrlKey: true, shiftKey: true },
  ]) {
    const ev = new win.KeyboardEvent('keydown', { ...init, bubbles: true, cancelable: true })
    outsideEl.dispatchEvent(ev)
    assert.equal(ev.defaultPrevented, false, `${init.key} must not be prevented when editorFocused=true`)
  }
  assert.deepEqual(triggered, [])

  // Reload guard (F5 / Ctrl+R) STILL blocks browser reload even when editorFocused=true
  const f5Event = new win.KeyboardEvent('keydown', { key: 'F5', bubbles: true, cancelable: true })
  outsideEl.dispatchEvent(f5Event)
  assert.equal(f5Event.defaultPrevented, true, 'F5 browser reload guard should still preventDefault')

  const ctrlREvent = new win.KeyboardEvent('keydown', { key: 'r', ctrlKey: true, bubbles: true, cancelable: true })
  outsideEl.dispatchEvent(ctrlREvent)
  assert.equal(ctrlREvent.defaultPrevented, true, 'Ctrl+R browser reload guard should still preventDefault')

  // 2. Negative counter-example: editorFocused = false, but event target is inside .monaco-editor
  manager.setContextKey('editorFocused', false)
  const monacoInput = doc.querySelector('.monaco-editor .inputarea')
  assert.equal(isTargetInsideMonaco(monacoInput), true)
  const monacoCtrlK = new win.KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true })
  monacoInput.dispatchEvent(monacoCtrlK)
  assert.equal(monacoCtrlK.defaultPrevented, false)
  assert.deepEqual(triggered, [])

  // 3. Positive: unfocused & outside .monaco-editor -> workbench bindings fire normally
  for (const init of [
    { key: 'k', ctrlKey: true },
    { key: 'f', ctrlKey: true },
    { key: 'Escape' },
  ]) {
    const ev = new win.KeyboardEvent('keydown', { ...init, bubbles: true, cancelable: true })
    outsideEl.dispatchEvent(ev)
    assert.equal(ev.defaultPrevented, true, `${init.key} should fire when unfocused`)
  }
  assert.deepEqual(triggered, ['ctrl+k', 'ctrl+f', 'escape'])

  // 4. Negative counter-example: already defaultPrevented event is not re-handled
  const prePrevented = new win.KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true })
  prePrevented.preventDefault()
  outsideEl.dispatchEvent(prePrevented)
  assert.equal(triggered.length, 3)

  detach()
  assert.equal(removedFlags[0].options, false)
  assert.equal(isEditorEditingShortcut('ctrl+k'), true)
  assert.equal(typeof useContextKeyHotkeys, 'function')
})

test('asyncGuard: out-of-order stale response is discarded cleanly and prior AbortController is aborted', async () => {
  const guard = createLatestAsyncGuard()

  let resolveFirst
  let resolveSecond
  const signals = []
  const staleChecks = []

  const firstPromise = guard.run(
    (ctx) =>
      new Promise((resolve) => {
        signals.push(ctx.signal)
        staleChecks.push(ctx.isStale)
        resolveFirst = () => resolve('stale-tab-a')
      }),
  )

  assert.equal(signals[0].aborted, false)
  assert.equal(staleChecks[0](), false)

  const secondPromise = guard.run(
    (ctx) =>
      new Promise((resolve) => {
        signals.push(ctx.signal)
        staleChecks.push(ctx.isStale)
        resolveSecond = () => resolve('fresh-tab-b')
      }),
  )

  // Starting second request immediately aborts first AbortController and marks first stale
  assert.equal(signals[0].aborted, true)
  assert.equal(staleChecks[0](), true)
  assert.equal(signals[1].aborted, false)
  assert.equal(staleChecks[1](), false)

  // Out-of-order resolution: second finishes first, first resolves AFTER second
  resolveSecond()
  const secondResult = await secondPromise
  assert.deepEqual(secondResult, { ok: true, value: 'fresh-tab-b', version: 2 })

  resolveFirst()
  const firstResult = await firstPromise
  assert.deepEqual(firstResult, { ok: false, stale: true, version: 1 })
  assert.equal(guard.isStale(1), true)
  assert.equal(guard.isStale(2), false)

  // KeyedTaskRunner isolates distinct keys while cancelling same-key superseded tasks
  const runner = new KeyedTaskRunner()
  const keySignals = {}
  let resolveA1
  let resolveB1

  const pA1 = runner.run('tab-a', (ctx) => {
    keySignals.a1 = ctx.signal
    return new Promise((r) => {
      resolveA1 = r
    })
  })
  const pB1 = runner.run('tab-b', (ctx) => {
    keySignals.b1 = ctx.signal
    return new Promise((r) => {
      resolveB1 = r
    })
  })

  // Running 'tab-b' must NOT abort 'tab-a'
  assert.equal(keySignals.a1.aborted, false)
  assert.equal(keySignals.b1.aborted, false)

  // Running a newer 'tab-a' MUST abort previous 'tab-a'
  const pA2 = runner.run('tab-a', async () => 'a2-done')
  assert.equal(keySignals.a1.aborted, true)
  assert.equal(keySignals.b1.aborted, false)

  resolveA1('a1-late')
  resolveB1('b1-done')

  assert.deepEqual(await pA1, { ok: false, stale: true, version: 1 })
  assert.deepEqual(await pA2, { ok: true, value: 'a2-done', version: 2 })
  assert.deepEqual(await pB1, { ok: true, value: 'b1-done', version: 1 })

  runner.dispose()
  guard.dispose()
})

test('Component contract: MonacoCodeEditor.vue and MonacoDiffEditor.vue satisfy lazy load, shallowRef/markRaw, dispose, and containsUserEdits invariants', () => {
  const codeEditorSource = readFileSync(resolve(srcDir, 'components/MonacoCodeEditor.vue'), 'utf8')
  const diffEditorSource = readFileSync(resolve(srcDir, 'components/MonacoDiffEditor.vue'), 'utf8')

  // 1. Dynamic import('monaco-editor') only (never top-level static runtime import from 'monaco-editor')
  assert.match(codeEditorSource, /import\(['"]monaco-editor['"]\)/)
  assert.match(diffEditorSource, /import\(['"]monaco-editor['"]\)/)
  assert.doesNotMatch(codeEditorSource, /^import\s+(?!type\b).*from\s+['"]monaco-editor['"]/m)
  assert.doesNotMatch(diffEditorSource, /^import\s+(?!type\b).*from\s+['"]monaco-editor['"]/m)

  // 2. shallowRef + markRaw (never deep-reactive ref for Monaco editor or ITextModel)
  assert.match(codeEditorSource, /\bshallowRef\b/)
  assert.match(codeEditorSource, /\bmarkRaw\b/)
  assert.doesNotMatch(codeEditorSource, /\bref\s*</)
  assert.match(diffEditorSource, /\bshallowRef\b/)
  assert.match(diffEditorSource, /\bmarkRaw\b/)
  assert.doesNotMatch(diffEditorSource, /\bref\s*</)

  // 3. Clean disposal on unmount (editor + models)
  assert.match(codeEditorSource, /onBeforeUnmount/)
  assert.match(codeEditorSource, /editorInstance\.setModel\(null\)/)
  assert.match(codeEditorSource, /editorInstance\.dispose\(\)/)
  assert.match(codeEditorSource, /model\.dispose\(\)/)

  assert.match(diffEditorSource, /onBeforeUnmount/)
  assert.match(diffEditorSource, /diffEditor\.setModel\(null\)/)
  assert.match(diffEditorSource, /diffEditor\.dispose\(\)/)
  assert.match(diffEditorSource, /origModel\.dispose\(\)/)
  assert.match(diffEditorSource, /modModel\.dispose\(\)/)

  // 4. MonacoCodeEditor markers, save shortcut, focus state, theme bridge, asyncGuard
  assert.match(codeEditorSource, /setModelMarkers\(model,\s*['"]workfunny-lsp['"]/)
  assert.match(codeEditorSource, /addCommand\(.*KeyMod\.CtrlCmd\s*\|\s*monaco\.KeyCode\.KeyS/)
  assert.match(codeEditorSource, /onDidFocusEditorWidget/)
  assert.match(codeEditorSource, /onDidBlurEditorWidget/)
  assert.match(codeEditorSource, /emit\(['"]editorFocused['"]/)
  assert.match(codeEditorSource, /registerAndApplyMonacoTheme/)
  assert.match(codeEditorSource, /observeThemeChanges/)
  assert.match(codeEditorSource, /createLatestAsyncGuard/)

  // 5. MonacoDiffEditor native diff options + containsUserEdits warning badge
  assert.match(diffEditorSource, /createDiffEditor/)
  assert.match(diffEditorSource, /hideUnchangedRegions/)
  assert.match(diffEditorSource, /renderSideBySide/)
  assert.match(diffEditorSource, /containsUserEdits/)
  assert.match(diffEditorSource, /含用户修改/)
})

test('RightPanel supports zoom & maximize and MonacoCodeEditor enables mouseWheelZoom', async () => {
  const rightPanelSource = readFileSync(
    resolve(__dirname, '../src/components/RightPanel.vue'),
    'utf8',
  )
  assert.match(rightPanelSource, /toggleRightPanelExpanded/)
  assert.match(rightPanelSource, /zoomIn\(\)/)
  assert.match(rightPanelSource, /zoomOut\(\)/)

  const codeEditorSource = readFileSync(
    resolve(__dirname, '../src/components/MonacoCodeEditor.vue'),
    'utf8',
  )
  assert.match(codeEditorSource, /mouseWheelZoom:\s*true/)
})

test('ChatWorkspace renders Antigravity-style live checklist without done strikethrough and chatStore clears stale steps on new turn', async () => {
  const chatWorkspaceSource = readFileSync(
    resolve(__dirname, '../src/components/ChatWorkspace.vue'),
    'utf8',
  )
  assert.match(chatWorkspaceSource, /class="plan-checklist"/)
  assert.match(chatWorkspaceSource, /class="step-dots-spin"/)
  assert.match(chatWorkspaceSource, /step\.status === 'blocked'/)
  assert.match(chatWorkspaceSource, /step\.status === 'skipped'/)
  assert.doesNotMatch(chatWorkspaceSource, /\.plan-step\.done\s*\{[^}]*line-through/)

  const chatStoreSource = readFileSync(
    resolve(__dirname, '../src/stores/chat.ts'),
    'utf8',
  )
  assert.match(chatStoreSource, /!planReadyBySession\.value\[sid\] && workMode\.value !== 'plan'/)
})
