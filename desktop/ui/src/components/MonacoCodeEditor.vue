<script setup lang="ts">
import {
  markRaw,
  onBeforeUnmount,
  onMounted,
  shallowRef,
  watch,
} from 'vue'
import type { IDisposable, editor } from 'monaco-editor'
import type { ThemeId } from '@/bridge/types'
import { createLatestAsyncGuard } from '@/utils/asyncGuard'
import {
  applyMonacoLanguageRouting,
  hasActiveLspForLanguage,
} from '@/utils/monacoLanguageRouting'
import {
  isThemeId,
  observeThemeChanges,
  registerAndApplyMonacoTheme,
} from '@/utils/monacoThemeBridge'

export interface MonacoDiagnosticMarker {
  startLineNumber: number
  startColumn: number
  endLineNumber: number
  endColumn: number
  message: string
  severity?: 'error' | 'warning' | 'info' | 'hint' | number
  code?: string
  source?: string
}

const props = withDefaults(
  defineProps<{
    modelValue: string
    language?: string
    path?: string
    readOnly?: boolean
    theme?: ThemeId
    activeLspLanguages?: Iterable<string>
    hasActiveBackendLsp?: boolean
    diagnostics?: MonacoDiagnosticMarker[]
    loadContent?: (ctx: { path?: string; signal: AbortSignal }) => Promise<string>
    options?: editor.IStandaloneEditorConstructionOptions
  }>(),
  {
    language: 'plaintext',
    path: undefined,
    readOnly: false,
    theme: undefined,
    activeLspLanguages: () => [],
    hasActiveBackendLsp: false,
    diagnostics: () => [],
    loadContent: undefined,
    options: undefined,
  },
)

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void
  (e: 'save', payload: { value: string; path?: string }): void
  (e: 'editorFocused', focused: boolean): void
  (e: 'ready'): void
  (e: 'error', message: string): void
}>()

const containerRef = shallowRef<HTMLElement | null>(null)
const monacoRef = shallowRef<typeof import('monaco-editor') | null>(null)
const editorRef = shallowRef<editor.IStandaloneCodeEditor | null>(null)
const modelRef = shallowRef<editor.ITextModel | null>(null)
const isLoading = shallowRef(true)
const loadError = shallowRef<string | null>(null)

const loadGuard = createLatestAsyncGuard()
const disposables: IDisposable[] = []
let stopThemeObserver: (() => void) | null = null
let resizeObserver: ResizeObserver | null = null
let unmounted = false
let applyingExternalValue = false
let modelCounter = 0

function resolveActiveTheme(): ThemeId {
  if (props.theme && isThemeId(props.theme)) {
    return props.theme
  }
  if (typeof document !== 'undefined') {
    const attr = document.documentElement.getAttribute('data-theme')
    if (isThemeId(attr)) {
      return attr
    }
  }
  return 'warm-jade'
}

function buildUniqueModelUri(
  monaco: typeof import('monaco-editor'),
  rawPath?: string,
): import('monaco-editor').Uri {
  modelCounter += 1
  const cleanPath = (rawPath || `untitled-${modelCounter}.txt`).replace(/\\/g, '/')
  const baseUri = /^[a-zA-Z]:\//.test(cleanPath) || cleanPath.startsWith('/')
    ? monaco.Uri.file(cleanPath)
    : monaco.Uri.file(`/${cleanPath.replace(/^\/+/, '')}`)

  if (!monaco.editor.getModel(baseUri)) {
    return baseUri
  }
  return baseUri.with({ query: `wfInstance=${modelCounter}-${Date.now()}` })
}

function clampNumber(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min
  return Math.min(max, Math.max(min, Math.trunc(value)))
}

function resolveMarkerSeverity(
  monaco: typeof import('monaco-editor'),
  severity: MonacoDiagnosticMarker['severity'],
): import('monaco-editor').MarkerSeverity {
  if (typeof severity === 'number') {
    return severity as import('monaco-editor').MarkerSeverity
  }
  switch (severity) {
    case 'warning':
      return monaco.MarkerSeverity.Warning
    case 'info':
      return monaco.MarkerSeverity.Info
    case 'hint':
      return monaco.MarkerSeverity.Hint
    case 'error':
    default:
      return monaco.MarkerSeverity.Error
  }
}

function syncDiagnosticsMarkers(): void {
  const monaco = monacoRef.value
  const model = modelRef.value
  if (!monaco || !model || model.isDisposed()) return

  const lineCount = Math.max(1, model.getLineCount())
  const markers: editor.IMarkerData[] = (props.diagnostics ?? []).map((diag) => {
    const startLineNumber = clampNumber(diag.startLineNumber, 1, lineCount)
    const endLineNumber = clampNumber(diag.endLineNumber, startLineNumber, lineCount)
    const startMaxCol = Math.max(1, model.getLineMaxColumn(startLineNumber))
    const endMaxCol = Math.max(1, model.getLineMaxColumn(endLineNumber))
    const startColumn = clampNumber(diag.startColumn, 1, startMaxCol)
    const minEndCol = startLineNumber === endLineNumber ? startColumn : 1
    const endColumn = clampNumber(diag.endColumn, minEndCol, endMaxCol)

    return {
      severity: resolveMarkerSeverity(monaco, diag.severity),
      message: diag.message || '',
      startLineNumber,
      startColumn,
      endLineNumber,
      endColumn,
      code: diag.code,
      source: diag.source ?? 'workfunny-lsp',
    }
  })

  monaco.editor.setModelMarkers(model, 'workfunny-lsp', markers)
}

function getEffectiveActiveLspLanguages(): string[] {
  const langs = new Set<string>(props.activeLspLanguages ?? [])
  if (props.hasActiveBackendLsp && props.language) {
    langs.add(props.language)
  }
  return Array.from(langs)
}

function syncLanguageAndRouting(): void {
  const monaco = monacoRef.value
  const editorInstance = editorRef.value
  const model = modelRef.value
  if (!monaco) return

  const effectiveLspLangs = getEffectiveActiveLspLanguages()
  applyMonacoLanguageRouting(monaco, effectiveLspLangs)

  const targetLang = props.language || 'plaintext'
  if (model && !model.isDisposed()) {
    monaco.editor.setModelLanguage(model, targetLang)
  }

  if (editorInstance) {
    const lspActive =
      Boolean(props.hasActiveBackendLsp) ||
      hasActiveLspForLanguage(targetLang, effectiveLspLangs)
    editorInstance.updateOptions({
      wordBasedSuggestions: lspActive ? 'off' : 'currentDocument',
    })
  }
}

function replaceOwnedModel(
  monaco: typeof import('monaco-editor'),
  editorInstance: editor.IStandaloneCodeEditor,
  content: string,
  language: string,
  path?: string,
): void {
  const previousModel = modelRef.value
  const uri = buildUniqueModelUri(monaco, path)
  const nextModel = markRaw(monaco.editor.createModel(content, language, uri))

  applyingExternalValue = true
  try {
    modelRef.value = nextModel
    editorInstance.setModel(nextModel)
  } finally {
    applyingExternalValue = false
  }

  if (previousModel && !previousModel.isDisposed()) {
    monaco.editor.setModelMarkers(previousModel, 'workfunny-lsp', [])
    previousModel.dispose()
  }

  syncDiagnosticsMarkers()
}

async function resolveAndApplyTabContent(targetPath?: string): Promise<void> {
  const monaco = monacoRef.value
  const editorInstance = editorRef.value
  if (!monaco || !editorInstance) return

  if (!props.loadContent) {
    replaceOwnedModel(
      monaco,
      editorInstance,
      props.modelValue ?? '',
      props.language || 'plaintext',
      targetPath,
    )
    syncLanguageAndRouting()
    return
  }

  const loader = props.loadContent
  const result = await loadGuard.run(async ({ signal, isStale }) => {
    const loaded = await loader({ path: targetPath, signal })
    if (isStale() || unmounted) {
      return null
    }
    return loaded
  })

  if (!result.ok || result.value === null || unmounted) {
    return
  }

  replaceOwnedModel(
    monaco,
    editorInstance,
    result.value,
    props.language || 'plaintext',
    targetPath,
  )
  syncLanguageAndRouting()
  if (result.value !== props.modelValue) {
    emit('update:modelValue', result.value)
  }
}

onMounted(async () => {
  if (!containerRef.value) return

  try {
    const [monaco, workersMod] = await Promise.all([
      import('monaco-editor'),
      import('@/utils/monacoWorkers'),
    ])
    if (unmounted || !containerRef.value) return

    workersMod.ensureMonacoWorkersConfigured()
    monacoRef.value = monaco

    const initialTheme = resolveActiveTheme()
    registerAndApplyMonacoTheme(monaco, initialTheme)
    const effectiveLspLangs = getEffectiveActiveLspLanguages()
    applyMonacoLanguageRouting(monaco, effectiveLspLangs)

    const initialUri = buildUniqueModelUri(monaco, props.path)
    const initialModel = markRaw(
      monaco.editor.createModel(
        props.loadContent ? '' : (props.modelValue ?? ''),
        props.language || 'plaintext',
        initialUri,
      ),
    )
    modelRef.value = initialModel

    const lspActive =
      Boolean(props.hasActiveBackendLsp) ||
      hasActiveLspForLanguage(props.language, effectiveLspLangs)
    const editorInstance = markRaw(
      monaco.editor.create(containerRef.value, {
        model: initialModel,
        theme: initialTheme,
        readOnly: props.readOnly,
        automaticLayout: true,
        minimap: { enabled: false },
        scrollBeyondLastLine: false,
        fontSize: 13,
        lineHeight: 20,
        tabSize: 2,
        mouseWheelZoom: true,
        wordBasedSuggestions: lspActive ? 'off' : 'currentDocument',
        hover: { delay: 350 },
        ...props.options,
      }),
    )
    editorRef.value = editorInstance

    disposables.push(
      editorInstance.onDidChangeModelContent(() => {
        if (applyingExternalValue) return
        const activeModel = editorInstance.getModel()
        if (!activeModel || activeModel.isDisposed()) return
        emit('update:modelValue', activeModel.getValue())
      }),
    )

    disposables.push(
      editorInstance.onDidFocusEditorWidget(() => {
        emit('editorFocused', true)
      }),
    )

    disposables.push(
      editorInstance.onDidBlurEditorWidget(() => {
        emit('editorFocused', false)
      }),
    )

    editorInstance.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
      const activeModel = editorInstance.getModel()
      emit('save', {
        value: activeModel ? activeModel.getValue() : props.modelValue,
        path: props.path,
      })
    })

    stopThemeObserver = observeThemeChanges((nextTheme) => {
      if (props.theme) return
      if (monacoRef.value) {
        registerAndApplyMonacoTheme(monacoRef.value, nextTheme)
      }
    })

    if (typeof ResizeObserver !== 'undefined' && containerRef.value) {
      resizeObserver = new ResizeObserver(() => {
        editorRef.value?.layout()
      })
      resizeObserver.observe(containerRef.value)
    }

    if (props.loadContent) {
      await resolveAndApplyTabContent(props.path)
    } else {
      syncDiagnosticsMarkers()
    }

    isLoading.value = false
    emit('ready')
  } catch (err) {
    isLoading.value = false
    const msg = err instanceof Error ? err.message : String(err)
    loadError.value = msg
    emit('error', msg)
  }
})

watch(
  () => props.modelValue,
  (nextValue) => {
    if (props.loadContent) return
    const model = modelRef.value
    if (!model || model.isDisposed()) return
    if (model.getValue() === nextValue) return
    applyingExternalValue = true
    try {
      model.setValue(nextValue ?? '')
    } finally {
      applyingExternalValue = false
    }
    syncDiagnosticsMarkers()
  },
)

watch(
  () => props.path,
  (nextPath, prevPath) => {
    if (nextPath === prevPath) return
    void resolveAndApplyTabContent(nextPath)
  },
)

watch(
  () => [props.language, props.activeLspLanguages, props.hasActiveBackendLsp] as const,
  () => {
    syncLanguageAndRouting()
  },
  { deep: false },
)

watch(
  () => props.readOnly,
  (nextReadOnly) => {
    editorRef.value?.updateOptions({ readOnly: nextReadOnly })
  },
)

watch(
  () => props.theme,
  (nextTheme) => {
    if (!monacoRef.value || !nextTheme || !isThemeId(nextTheme)) return
    registerAndApplyMonacoTheme(monacoRef.value, nextTheme)
  },
)

watch(
  () => props.diagnostics,
  () => {
    syncDiagnosticsMarkers()
  },
  { deep: false },
)

onBeforeUnmount(() => {
  unmounted = true
  loadGuard.dispose()
  emit('editorFocused', false)

  if (stopThemeObserver) {
    stopThemeObserver()
    stopThemeObserver = null
  }
  if (resizeObserver) {
    resizeObserver.disconnect()
    resizeObserver = null
  }

  for (const d of disposables.splice(0, disposables.length)) {
    d.dispose()
  }

  const monaco = monacoRef.value
  const editorInstance = editorRef.value
  const model = modelRef.value

  if (editorInstance) {
    editorInstance.setModel(null)
    editorInstance.dispose()
    editorRef.value = null
  }
  if (model && !model.isDisposed()) {
    if (monaco) {
      monaco.editor.setModelMarkers(model, 'workfunny-lsp', [])
    }
    model.dispose()
    modelRef.value = null
  }
  monacoRef.value = null
})

defineExpose({
  focus: () => editorRef.value?.focus(),
  layout: () => editorRef.value?.layout(),
  getEditor: () => editorRef.value,
})
</script>

<template>
  <div class="wf-monaco-editor-root">
    <div v-if="isLoading" class="wf-monaco-loading">加载编辑器...</div>
    <div v-else-if="loadError" class="wf-monaco-error">{{ loadError }}</div>
    <div ref="containerRef" class="wf-monaco-container" />
  </div>
</template>

<style scoped>
.wf-monaco-editor-root {
  position: relative;
  width: 100%;
  height: 100%;
  min-height: 120px;
  background: var(--bg-code);
  overflow: hidden;
}

.wf-monaco-container {
  width: 100%;
  height: 100%;
}

.wf-monaco-loading,
.wf-monaco-error {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  font-size: 12px;
  color: var(--text-muted);
  background: var(--bg-code);
  z-index: 1;
}

.wf-monaco-error {
  color: var(--danger);
  padding: 12px;
}
</style>
