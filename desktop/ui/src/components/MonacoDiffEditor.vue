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
import { applyMonacoLanguageRouting } from '@/utils/monacoLanguageRouting'
import {
  isThemeId,
  observeThemeChanges,
  registerAndApplyMonacoTheme,
} from '@/utils/monacoThemeBridge'

const props = withDefaults(
  defineProps<{
    originalText: string
    modifiedText: string
    language?: string
    theme?: ThemeId
    containsUserEdits?: boolean
    renderSideBySide?: boolean
    hideUnchangedRegions?: boolean
    readOnly?: boolean
    originalPath?: string
    modifiedPath?: string
    activeLspLanguages?: Iterable<string>
    options?: editor.IStandaloneDiffEditorConstructionOptions
  }>(),
  {
    language: 'plaintext',
    theme: undefined,
    containsUserEdits: false,
    renderSideBySide: true,
    hideUnchangedRegions: true,
    readOnly: true,
    originalPath: undefined,
    modifiedPath: undefined,
    activeLspLanguages: () => [],
    options: undefined,
  },
)

const emit = defineEmits<{
  (e: 'update:renderSideBySide', value: boolean): void
  (e: 'editorFocused', focused: boolean): void
  (e: 'ready'): void
  (e: 'error', message: string): void
}>()

const containerRef = shallowRef<HTMLElement | null>(null)
const monacoRef = shallowRef<typeof import('monaco-editor') | null>(null)
const diffEditorRef = shallowRef<editor.IStandaloneDiffEditor | null>(null)
const originalModelRef = shallowRef<editor.ITextModel | null>(null)
const modifiedModelRef = shallowRef<editor.ITextModel | null>(null)
const sideBySide = shallowRef(props.renderSideBySide)
const isLoading = shallowRef(true)
const loadError = shallowRef<string | null>(null)

const diffGuard = createLatestAsyncGuard()
const disposables: IDisposable[] = []
let stopThemeObserver: (() => void) | null = null
let resizeObserver: ResizeObserver | null = null
let unmounted = false
let diffModelCounter = 0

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

function buildDiffModelUri(
  monaco: typeof import('monaco-editor'),
  kind: 'original' | 'modified',
  rawPath?: string,
): import('monaco-editor').Uri {
  diffModelCounter += 1
  const cleanPath = (rawPath || `diff-${kind}-${diffModelCounter}.txt`).replace(/\\/g, '/')
  const baseUri = /^[a-zA-Z]:\//.test(cleanPath) || cleanPath.startsWith('/')
    ? monaco.Uri.file(cleanPath)
    : monaco.Uri.file(`/${cleanPath.replace(/^\/+/, '')}`)

  return baseUri.with({
    query: `wfDiff=${kind}&seq=${diffModelCounter}-${Date.now()}`,
  })
}

function toggleSideBySide(): void {
  const next = !sideBySide.value
  sideBySide.value = next
  diffEditorRef.value?.updateOptions({ renderSideBySide: next })
  emit('update:renderSideBySide', next)
}

function syncModels(
  monaco: typeof import('monaco-editor'),
  diffEditor: editor.IStandaloneDiffEditor,
  origText: string,
  modText: string,
  lang: string,
): void {
  const prevOrig = originalModelRef.value
  const prevMod = modifiedModelRef.value

  const nextOrig = markRaw(
    monaco.editor.createModel(
      origText,
      lang,
      buildDiffModelUri(monaco, 'original', props.originalPath),
    ),
  )
  const nextMod = markRaw(
    monaco.editor.createModel(
      modText,
      lang,
      buildDiffModelUri(monaco, 'modified', props.modifiedPath),
    ),
  )

  originalModelRef.value = nextOrig
  modifiedModelRef.value = nextMod
  diffEditor.setModel({ original: nextOrig, modified: nextMod })

  if (prevOrig && !prevOrig.isDisposed()) {
    prevOrig.dispose()
  }
  if (prevMod && !prevMod.isDisposed()) {
    prevMod.dispose()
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
    applyMonacoLanguageRouting(monaco, props.activeLspLanguages)

    const diffEditor = markRaw(
      monaco.editor.createDiffEditor(containerRef.value, {
        theme: initialTheme,
        readOnly: props.readOnly,
        renderSideBySide: sideBySide.value,
        hideUnchangedRegions: {
          enabled: props.hideUnchangedRegions,
        },
        automaticLayout: true,
        scrollBeyondLastLine: false,
        fontSize: 13,
        lineHeight: 20,
        enableSplitViewResizing: true,
        ignoreTrimWhitespace: false,
        ...props.options,
      }),
    )
    diffEditorRef.value = diffEditor

    syncModels(
      monaco,
      diffEditor,
      props.originalText ?? '',
      props.modifiedText ?? '',
      props.language || 'plaintext',
    )

    const origEditor = diffEditor.getOriginalEditor()
    const modEditor = diffEditor.getModifiedEditor()
    disposables.push(
      origEditor.onDidFocusEditorWidget(() => emit('editorFocused', true)),
      origEditor.onDidBlurEditorWidget(() => emit('editorFocused', false)),
      modEditor.onDidFocusEditorWidget(() => emit('editorFocused', true)),
      modEditor.onDidBlurEditorWidget(() => emit('editorFocused', false)),
    )

    stopThemeObserver = observeThemeChanges((nextTheme) => {
      if (props.theme) return
      if (monacoRef.value) {
        registerAndApplyMonacoTheme(monacoRef.value, nextTheme)
      }
    })

    if (typeof ResizeObserver !== 'undefined' && containerRef.value) {
      resizeObserver = new ResizeObserver(() => {
        diffEditorRef.value?.layout()
      })
      resizeObserver.observe(containerRef.value)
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
  () => props.renderSideBySide,
  (next) => {
    sideBySide.value = next
    diffEditorRef.value?.updateOptions({ renderSideBySide: next })
  },
)

watch(
  () => props.hideUnchangedRegions,
  (next) => {
    diffEditorRef.value?.updateOptions({
      hideUnchangedRegions: { enabled: next },
    })
  },
)

watch(
  () => props.readOnly,
  (next) => {
    diffEditorRef.value?.updateOptions({ readOnly: next })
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
  () => [props.originalText, props.modifiedText, props.language] as const,
  async ([nextOrig, nextMod, nextLang]) => {
    const monaco = monacoRef.value
    const diffEditor = diffEditorRef.value
    if (!monaco || !diffEditor) return

    const res = await diffGuard.run(async ({ isStale }) => {
      if (isStale() || unmounted) return null
      return { nextOrig, nextMod, nextLang }
    })
    if (!res.ok || !res.value || unmounted) return

    const origModel = originalModelRef.value
    const modModel = modifiedModelRef.value
    const lang = res.value.nextLang || 'plaintext'

    if (origModel && !origModel.isDisposed() && modModel && !modModel.isDisposed()) {
      if (origModel.getValue() !== (res.value.nextOrig ?? '')) {
        origModel.setValue(res.value.nextOrig ?? '')
      }
      if (modModel.getValue() !== (res.value.nextMod ?? '')) {
        modModel.setValue(res.value.nextMod ?? '')
      }
      monaco.editor.setModelLanguage(origModel, lang)
      monaco.editor.setModelLanguage(modModel, lang)
    } else {
      syncModels(monaco, diffEditor, res.value.nextOrig ?? '', res.value.nextMod ?? '', lang)
    }
  },
)

onBeforeUnmount(() => {
  unmounted = true
  diffGuard.dispose()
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

  const diffEditor = diffEditorRef.value
  const origModel = originalModelRef.value
  const modModel = modifiedModelRef.value

  if (diffEditor) {
    diffEditor.setModel(null)
    diffEditor.dispose()
    diffEditorRef.value = null
  }
  if (origModel && !origModel.isDisposed()) {
    origModel.dispose()
    originalModelRef.value = null
  }
  if (modModel && !modModel.isDisposed()) {
    modModel.dispose()
    modifiedModelRef.value = null
  }
  monacoRef.value = null
})

defineExpose({
  layout: () => diffEditorRef.value?.layout(),
  getDiffEditor: () => diffEditorRef.value,
  toggleSideBySide,
})
</script>

<template>
  <div class="wf-monaco-diff-root">
    <div class="wf-monaco-diff-toolbar">
      <div class="wf-monaco-diff-meta">
        <span
          v-if="containsUserEdits"
          class="wf-user-edits-badge"
          title="在 Diff 基线之后存在用户手动保存，撤回前请注意保留人工修改"
        >
          含用户修改
        </span>
      </div>
      <div class="wf-monaco-diff-actions">
        <button
          type="button"
          class="wf-diff-mode-btn"
          :aria-pressed="sideBySide"
          @click="toggleSideBySide"
        >
          {{ sideBySide ? '并排对比' : '行内对比' }}
        </button>
      </div>
    </div>

    <div class="wf-monaco-diff-body">
      <div v-if="isLoading" class="wf-monaco-loading">加载差异对比...</div>
      <div v-else-if="loadError" class="wf-monaco-error">{{ loadError }}</div>
      <div ref="containerRef" class="wf-monaco-container" />
    </div>
  </div>
</template>

<style scoped>
.wf-monaco-diff-root {
  display: flex;
  flex-direction: column;
  width: 100%;
  height: 100%;
  min-height: 140px;
  background: var(--bg-code);
  overflow: hidden;
}

.wf-monaco-diff-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 10px;
  background: var(--bg-code-header);
  border-bottom: 1px solid var(--border-subtle);
  flex-shrink: 0;
}

.wf-monaco-diff-meta,
.wf-monaco-diff-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.wf-user-edits-badge {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
  color: var(--danger);
  background: var(--danger-soft);
  border: 1px solid var(--danger);
}

.wf-diff-mode-btn {
  padding: 3px 9px;
  border-radius: 6px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 11px;
  cursor: pointer;
}

.wf-diff-mode-btn:hover {
  background: var(--bg-surface-hover);
}

.wf-monaco-diff-body {
  position: relative;
  flex: 1 1 auto;
  min-height: 0;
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
