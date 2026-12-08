import type { Environment } from 'monaco-editor'
import editorWorker from 'monaco-editor/esm/vs/editor/editor.worker?worker'
import jsonWorker from 'monaco-editor/esm/vs/language/json/json.worker?worker'
import cssWorker from 'monaco-editor/esm/vs/language/css/css.worker?worker'
import htmlWorker from 'monaco-editor/esm/vs/language/html/html.worker?worker'
import tsWorker from 'monaco-editor/esm/vs/language/typescript/ts.worker?worker'

export type MonacoWorkerKind = 'json' | 'css' | 'html' | 'typescript' | 'editor'

export type MonacoWorkerGlobalTarget = {
  MonacoEnvironment?: Environment
}

const INSTALLED_GET_WORKER_MARKER = Symbol('workfunny.monacoGetWorker')

type MarkedGetWorker = NonNullable<Environment['getWorker']> & {
  [INSTALLED_GET_WORKER_MARKER]?: boolean
}

export function resolveMonacoWorkerKind(label: string): MonacoWorkerKind {
  const normalized = label.trim().toLowerCase()
  if (normalized === 'json' || normalized === 'jsonc') {
    return 'json'
  }
  if (normalized === 'css' || normalized === 'scss' || normalized === 'less') {
    return 'css'
  }
  if (normalized === 'html' || normalized === 'handlebars' || normalized === 'razor') {
    return 'html'
  }
  if (normalized === 'typescript' || normalized === 'javascript') {
    return 'typescript'
  }
  return 'editor'
}

export function createMonacoWorkerForLabel(label: string): Worker {
  switch (resolveMonacoWorkerKind(label)) {
    case 'json':
      return new jsonWorker()
    case 'css':
      return new cssWorker()
    case 'html':
      return new htmlWorker()
    case 'typescript':
      return new tsWorker()
    case 'editor':
    default:
      return new editorWorker()
  }
}

const installedGetWorker: MarkedGetWorker = (_workerId: string, label: string): Worker => {
  return createMonacoWorkerForLabel(label)
}
installedGetWorker[INSTALLED_GET_WORKER_MARKER] = true

function resolveDefaultGlobalTarget(): MonacoWorkerGlobalTarget {
  if (typeof self !== 'undefined') {
    return self as unknown as MonacoWorkerGlobalTarget
  }
  return globalThis as unknown as MonacoWorkerGlobalTarget
}

/**
 * Lazily and idempotently configures `self.MonacoEnvironment.getWorker`
 * using Vite ES module worker constructors.
 * Returns `true` if newly configured, or `false` if already initialized.
 */
export function ensureMonacoWorkersConfigured(
  target: MonacoWorkerGlobalTarget = resolveDefaultGlobalTarget(),
): boolean {
  const existing = target.MonacoEnvironment
  const currentGetWorker = existing?.getWorker as MarkedGetWorker | undefined
  if (currentGetWorker?.[INSTALLED_GET_WORKER_MARKER]) {
    return false
  }

  target.MonacoEnvironment = {
    ...(existing ?? {}),
    getWorker: installedGetWorker,
  }
  return true
}
