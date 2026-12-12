import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import { isUserDeclinedError, rpc } from '@/bridge/rpc'
import type {
  EditorDiffPreviewResult,
  EditorOpenResult,
  EditorSaveResult,
  EditorStatResult,
  FsChangedPayload,
  FsEntry,
  FsReadResult,
  LspDiagnosticItemDto,
  LspDiagnosticsUpdatedPayload,
  LspDocumentCloseResult,
  LspDocumentSyncResult,
  LspWorkspaceStatusDto,
  WorkspaceInfo,
  WorkspaceTrustStatusDto,
} from '@/bridge/types'
import { createLatestAsyncGuard, isAbortLikeError, KeyedTaskRunner } from '@/utils/asyncGuard'
import {
  normalizeFindFilesResult,
  normalizeListDirEntries,
  normalizeWorkspacesResult,
  resolveFsEntryPath,
} from '@/utils/fsEntries'
import { useAppStore } from './app'
import { useChatStore } from './chat'

export type EditorTabKind = 'code' | 'diff' | 'markdown' | 'office'

export interface FilePreviewTab {
  id: string
  title: string
  path: string
  relativePath: string
  content: string
  language: string
  loading: boolean
  error?: string
  isDirty: boolean
  etag?: string | null
  lastSavedEtag?: string | null
  encoding?: string
  hasBom?: boolean
  eol?: string
  tabKind: EditorTabKind
  version: number
  hasConflict?: boolean
  conflictDiskEtag?: string | null
  diffPreview?: EditorDiffPreviewResult | null
  diagnostics?: LspDiagnosticItemDto[]
  activeLsp?: boolean
  lspOpened?: boolean
  lspOpening?: boolean
  grantToken?: string | null
  targetLine?: number | null
  targetColumn?: number | null
  targetRequestToken?: number
}

const OFFICE_EXTENSIONS = new Set(['xlsx', 'xls', 'docx', 'doc', 'pptx', 'ppt', 'pdf'])
const MARKDOWN_EXTENSIONS = new Set(['md', 'markdown', 'mdx'])

export function inferLanguage(filePath: string): string {
  const fileName = filePath.split(/[\\/]/).pop()?.toLowerCase() || ''
  if (fileName === 'dockerfile' || fileName.startsWith('dockerfile.')) return 'dockerfile'
  if (fileName === '.env' || fileName.startsWith('.env.')) return 'ini'

  const ext = fileName.includes('.') ? fileName.split('.').pop() || '' : ''
  const map: Record<string, string> = {
    ts: 'typescript',
    tsx: 'typescript',
    mts: 'typescript',
    cts: 'typescript',
    js: 'javascript',
    jsx: 'javascript',
    mjs: 'javascript',
    cjs: 'javascript',
    wxs: 'javascript',
    vue: 'html',
    html: 'html',
    htm: 'html',
    wxml: 'html',
    ttml: 'html',
    swan: 'html',
    axml: 'html',
    xml: 'xml',
    svg: 'xml',
    csproj: 'xml',
    xaml: 'xml',
    json: 'json',
    jsonc: 'json',
    css: 'css',
    wxss: 'css',
    ttss: 'css',
    acss: 'css',
    scss: 'scss',
    less: 'less',
    cs: 'csharp',
    razor: 'razor',
    cshtml: 'razor',
    md: 'markdown',
    markdown: 'markdown',
    py: 'python',
    ps1: 'powershell',
    psm1: 'powershell',
    sh: 'shell',
    bash: 'shell',
    zsh: 'shell',
    bat: 'bat',
    cmd: 'bat',
    yml: 'yaml',
    yaml: 'yaml',
    toml: 'ini',
    ini: 'ini',
    conf: 'ini',
    env: 'ini',
    properties: 'ini',
    sql: 'sql',
    rs: 'rust',
    go: 'go',
    java: 'java',
    kt: 'kotlin',
    kts: 'kotlin',
    swift: 'swift',
    dart: 'dart',
    c: 'c',
    h: 'c',
    cpp: 'cpp',
    cc: 'cpp',
    cxx: 'cpp',
    hpp: 'cpp',
    php: 'php',
    rb: 'ruby',
    lua: 'lua',
    r: 'r',
    graphql: 'graphql',
    gql: 'graphql',
    dockerfile: 'dockerfile',
    xlsx: 'markdown',
    xls: 'markdown',
    docx: 'markdown',
    doc: 'markdown',
    pptx: 'markdown',
    ppt: 'markdown',
    pdf: 'markdown',
  }
  return map[ext] || 'plaintext'
}

export function inferTabKind(filePath: string): EditorTabKind {
  const ext = filePath.split('.').pop()?.toLowerCase() || ''
  if (OFFICE_EXTENSIONS.has(ext)) return 'office'
  if (MARKDOWN_EXTENSIONS.has(ext)) return 'markdown'
  return 'code'
}

function normalizePathKey(rawPath: string): string {
  return rawPath.trim().replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase()
}

function isSameWorkspacePath(a?: string | null, b?: string | null): boolean {
  if (!a || !b) return false
  return normalizePathKey(a) === normalizePathKey(b)
}

function isPathWithinWorkspace(targetPath: string, workspacePath?: string | null): boolean {
  const wsKey = workspacePath ? normalizePathKey(workspacePath) : ''
  const fileKey = normalizePathKey(targetPath)
  if (!wsKey || !fileKey) return false
  return fileKey === wsKey || fileKey.startsWith(`${wsKey}/`)
}

const TAB_INSTANCE_TOKEN = Symbol('tabInstanceToken')
let nextTabInstanceSeq = 0

function getTabInstanceToken(tab: FilePreviewTab): number {
  const rec = tab as FilePreviewTab & { [TAB_INSTANCE_TOKEN]?: number }
  if (typeof rec[TAB_INSTANCE_TOKEN] !== 'number') {
    nextTabInstanceSeq += 1
    Object.defineProperty(tab, TAB_INSTANCE_TOKEN, {
      value: nextTabInstanceSeq,
      enumerable: false,
      configurable: false,
      writable: false,
    })
  }
  return rec[TAB_INSTANCE_TOKEN]!
}

function doesTabMatchChangedPath(
  tab: FilePreviewTab,
  changedPath: string,
  workspacePath?: string,
): boolean {
  const changedKey = normalizePathKey(changedPath)
  if (!changedKey) return false
  if (normalizePathKey(tab.path) === changedKey) {
    return !workspacePath || isPathWithinWorkspace(tab.path, workspacePath)
  }
  if (workspacePath && !isPathWithinWorkspace(tab.path, workspacePath)) {
    return false
  }
  if (normalizePathKey(tab.relativePath) === changedKey) return true
  if (workspacePath) {
    const joined = `${workspacePath.replace(/[\\/]+$/, '')}/${changedPath.replace(/^[\\/]+/, '')}`
    if (normalizePathKey(tab.path) === normalizePathKey(joined)) return true
  }
  return false
}

export const FS_CHANGE_COALESCE_WINDOW_MS = 500

export interface FsChangeCoalesceEvent {
  changedPaths?: readonly string[] | null
  overflow?: boolean
  workspacePath?: string
}

export interface FsChangeCoalesceFlush {
  changedPaths: string[]
  overflow: boolean
  reconcileAll: boolean
  workspacePath?: string
}

export interface FsChangeCoalescer {
  push: (event: FsChangeCoalesceEvent) => Promise<void>
  dispose: () => void
}

export interface FsChangeCoalescerOptions {
  windowMs?: number
  schedule: (callback: () => void, delayMs: number) => unknown
  cancel: (handle: unknown) => void
  onFlush: (batch: FsChangeCoalesceFlush) => void | Promise<void>
}

export function createFsChangeCoalescer(options: FsChangeCoalescerOptions): FsChangeCoalescer {
  const windowMs = options.windowMs ?? FS_CHANGE_COALESCE_WINDOW_MS
  const paths = new Set<string>()
  let overflow = false
  let reconcileAll = false
  let workspacePath: string | undefined
  let pending = false
  let disposed = false
  let timer: unknown = null
  let waiters: Array<{ resolve: () => void; reject: (error: unknown) => void }> = []
  let flushChain: Promise<void> = Promise.resolve()

  function takeBatch(): {
    batch: FsChangeCoalesceFlush
    waiters: Array<{ resolve: () => void; reject: (error: unknown) => void }>
  } {
    const batch: FsChangeCoalesceFlush = {
      changedPaths: [...paths],
      overflow,
      reconcileAll: reconcileAll || overflow || paths.size === 0,
      workspacePath,
    }
    const currentWaiters = waiters
    paths.clear()
    overflow = false
    reconcileAll = false
    workspacePath = undefined
    pending = false
    waiters = []
    return { batch, waiters: currentWaiters }
  }

  function arm(): void {
    if (timer != null || disposed || !pending) return
    timer = options.schedule(() => {
      timer = null
      if (disposed || !pending) return
      const taken = takeBatch()
      const run = flushChain.catch(() => undefined).then(() => options.onFlush(taken.batch))
      flushChain = run.then(
        () => {
          for (const waiter of taken.waiters) waiter.resolve()
        },
        (error: unknown) => {
          for (const waiter of taken.waiters) waiter.reject(error)
        },
      )
    }, windowMs)
  }

  return {
    push(event: FsChangeCoalesceEvent): Promise<void> {
      if (disposed) return Promise.resolve()
      pending = true
      const list = event.changedPaths
      if (!list || list.length === 0) {
        reconcileAll = true
      } else {
        for (const path of list) {
          if (typeof path === 'string') paths.add(path)
        }
      }
      if (event.overflow) {
        overflow = true
        reconcileAll = true
      }
      if (event.workspacePath) {
        workspacePath = event.workspacePath
      }
      const promise = new Promise<void>((resolve, reject) => {
        waiters.push({ resolve, reject })
      })
      arm()
      return promise
    },
    dispose(): void {
      if (disposed) return
      disposed = true
      if (timer != null) {
        options.cancel(timer)
        timer = null
      }
      const pendingWaiters = waiters
      waiters = []
      pending = false
      paths.clear()
      overflow = false
      reconcileAll = false
      workspacePath = undefined
      for (const waiter of pendingWaiters) waiter.resolve()
    },
  }
}

export const useWorkspaceStore = defineStore('workspace', () => {
  const workspaces = ref<WorkspaceInfo[]>([])
  const activeWorkspace = ref<WorkspaceInfo | null>(null)
  const currentDirPath = ref<string>('')
  const treeEntries = ref<Record<string, FsEntry[]>>({})
  const expandedDirs = ref<Set<string>>(new Set())
  const loadingDirs = ref<Set<string>>(new Set())
  const selectedTreePath = ref<string>('')
  const openTabs = ref<FilePreviewTab[]>([])
  const activeTabId = ref<string>('__files__')
  const loadingTree = ref(false)
  const workspaceTrust = ref<WorkspaceTrustStatusDto | null>(null)
  const activeLspLanguages = ref<string[]>([])

  const tabTaskRunner = new KeyedTaskRunner()
  const activeSwitchGuard = createLatestAsyncGuard()
  const inFlightDidOpens = new Map<string, Promise<boolean>>()
  const lastSyncedLspState = new WeakMap<FilePreviewTab, { version: number; text: string }>()

  let initialized = false
  let workspaceEpoch = 0
  const unsubEvents: Array<() => void> = []

  const activeFileTab = computed(() =>
    openTabs.value.find((t) => t.id === activeTabId.value) ?? null,
  )

  function init(): void {
    if (initialized) return
    initialized = true

    unsubEvents.push(
      rpc.on<FsChangedPayload>('fs.changed', (payload) => {
        void handleFsChanged(payload)
      }),
      rpc.on<LspDiagnosticsUpdatedPayload>('lsp.diagnostics', (payload) => {
        if (!payload?.path) return
        const activeWsPath = activeWorkspace.value?.path
        if (payload.workspacePath && !isSameWorkspacePath(payload.workspacePath, activeWsPath)) {
          return
        }
        const wsPath = payload.workspacePath || activeWsPath
        for (const tab of openTabs.value) {
          if (tab.tabKind !== 'diff' && doesTabMatchChangedPath(tab, payload.path, wsPath)) {
            tab.diagnostics = Array.isArray(payload.diagnostics) ? payload.diagnostics : []
          }
        }
      }),
      rpc.on<WorkspaceTrustStatusDto>('workspace.trustChanged', (payload) => {
        if (!payload) return
        const activePath = activeWorkspace.value?.path
        const matchesActive =
          isSameWorkspacePath(activePath, payload.workspacePath) ||
          isSameWorkspacePath(activePath, payload.canonicalPath)

        if (!payload.isTrusted) {
          for (const tab of openTabs.value) {
            const belongsToRevokedWs =
              isPathWithinWorkspace(tab.path, payload.workspacePath) ||
              isPathWithinWorkspace(tab.path, payload.canonicalPath)
            if (belongsToRevokedWs) {
              tab.activeLsp = false
              tab.lspOpened = false
              tab.lspOpening = false
              lastSyncedLspState.delete(tab)
            }
          }
          if (matchesActive) {
            activeLspLanguages.value = []
            workspaceTrust.value = payload
          }
        } else if (matchesActive && activePath) {
          workspaceTrust.value = payload
          void refreshWorkspaceMetadata(activePath).then(() =>
            syncOpenWorkspaceTabsWithLsp(activePath),
          )
        }
      }),
    )
  }

  function resetWorkspaceScopedState(nextWorkspacePath: string): void {
    const prevPath = activeWorkspace.value?.path
    const changed = !prevPath || normalizePathKey(prevPath) !== normalizePathKey(nextWorkspacePath)
    workspaceEpoch += 1
    if (changed) {
      activeLspLanguages.value = []
      workspaceTrust.value = null
      for (const tab of openTabs.value) {
        tab.activeLsp = false
        tab.lspOpened = false
        tab.lspOpening = false
        lastSyncedLspState.delete(tab)
      }
    }
  }

  async function refreshLspStatus(expectedWorkspacePath?: string): Promise<void> {
    const wsPath = expectedWorkspacePath ?? activeWorkspace.value?.path
    if (!wsPath) return
    const epochAtStart = workspaceEpoch
    try {
      const lspRes = await rpc.call<LspWorkspaceStatusDto>('lsp.status', {
        workspacePath: wsPath,
      })
      if (epochAtStart !== workspaceEpoch) return
      if (
        activeWorkspace.value?.path &&
        normalizePathKey(activeWorkspace.value.path) !== normalizePathKey(wsPath)
      ) {
        return
      }
      if (lspRes) {
        activeLspLanguages.value = Array.isArray(lspRes.activeLanguages)
          ? lspRes.activeLanguages
          : []
        syncTabsActiveLsp()
      }
    } catch {
      // Non-fatal if lsp.status fails
    }
  }

  async function refreshWorkspaceMetadata(wsPath: string): Promise<void> {
    if (!wsPath) return
    const epochAtStart = workspaceEpoch
    const [trustRes, lspRes] = await Promise.allSettled([
      rpc.call<WorkspaceTrustStatusDto>('workspace.getTrustStatus', { workspacePath: wsPath }),
      rpc.call<LspWorkspaceStatusDto>('lsp.status', { workspacePath: wsPath }),
    ])
    if (epochAtStart !== workspaceEpoch) return
    if (
      activeWorkspace.value?.path &&
      normalizePathKey(activeWorkspace.value.path) !== normalizePathKey(wsPath)
    ) {
      return
    }
    if (trustRes.status === 'fulfilled' && trustRes.value) {
      workspaceTrust.value = trustRes.value
    }
    if (lspRes.status === 'fulfilled' && lspRes.value) {
      activeLspLanguages.value = Array.isArray(lspRes.value.activeLanguages)
        ? lspRes.value.activeLanguages
        : []
      syncTabsActiveLsp()
    }
  }

  function syncTabsActiveLsp(): void {
    const activeWsPath = activeWorkspace.value?.path
    for (const tab of openTabs.value) {
      const supportsLsp =
        (tab.tabKind === 'code' || tab.tabKind === 'markdown') &&
        !tab.grantToken &&
        (!activeWsPath || isPathWithinWorkspace(tab.path, activeWsPath))
      if (supportsLsp) {
        tab.activeLsp = isLanguageActiveInLsp(tab.language)
      } else {
        tab.activeLsp = false
      }
    }
  }

  async function syncOpenWorkspaceTabsWithLsp(
    workspacePath: string | null | undefined,
  ): Promise<void> {
    if (!workspacePath) return
    if (!isSameWorkspacePath(activeWorkspace.value?.path, workspacePath)) return
    if (workspaceTrust.value?.isTrusted !== true) return
    const tabsToSync = openTabs.value.filter(
      (tab) =>
        (tab.tabKind === 'code' || tab.tabKind === 'markdown') &&
        !tab.grantToken &&
        tab.lspOpened !== true &&
        !tab.loading &&
        isPathWithinWorkspace(tab.path, workspacePath),
    )
    if (tabsToSync.length === 0) return
    await Promise.all(tabsToSync.map((tab) => syncTabWithLsp(tab)))
  }

  async function trustActiveWorkspace(trusted = true): Promise<WorkspaceTrustStatusDto | null> {
    const wsPath = activeWorkspace.value?.path
    if (!wsPath) return null
    let res: WorkspaceTrustStatusDto
    try {
      res = await rpc.call<WorkspaceTrustStatusDto>('workspace.trust', {
        workspacePath: wsPath,
        trusted,
      })
    } catch (err) {
      if (isUserDeclinedError(err)) {
        return null
      }
      throw err
    }
    workspaceTrust.value = res
    if (res && !res.isTrusted) {
      for (const tab of openTabs.value) {
        if (
          isPathWithinWorkspace(tab.path, res.workspacePath ?? wsPath) ||
          isPathWithinWorkspace(tab.path, res.canonicalPath)
        ) {
          tab.activeLsp = false
          tab.lspOpened = false
          tab.lspOpening = false
          lastSyncedLspState.delete(tab)
        }
      }
      activeLspLanguages.value = []
    }
    await refreshWorkspaceMetadata(wsPath)
    if (res?.isTrusted === true) {
      await syncOpenWorkspaceTabsWithLsp(wsPath)
    }
    return res
  }

  const PREFER_TEMPORARY_MODE_KEY = 'workfunny.preferTemporaryMode'

  function readPreferTemporaryMode(): boolean {
    try {
      return typeof localStorage !== 'undefined' && localStorage.getItem(PREFER_TEMPORARY_MODE_KEY) === '1'
    } catch {
      return false
    }
  }

  function writePreferTemporaryMode(enabled: boolean): void {
    try {
      if (typeof localStorage === 'undefined') return
      if (enabled) {
        localStorage.setItem(PREFER_TEMPORARY_MODE_KEY, '1')
      } else {
        localStorage.removeItem(PREFER_TEMPORARY_MODE_KEY)
      }
    } catch {
      // ignore storage errors
    }
  }

  async function loadWorkspaces(): Promise<void> {
    init()
    try {
      const res = await rpc.call<
        { workspaces?: WorkspaceInfo[]; activeWorkspaceId?: string } | WorkspaceInfo[]
      >('fs.listWorkspaces')
      const normalized = normalizeWorkspacesResult(res)
      workspaces.value = normalized.workspaces
      if (readPreferTemporaryMode()) {
        resetWorkspaceScopedState('')
        activeWorkspace.value = null
        currentDirPath.value = ''
        if (openTabs.value.length === 0) {
          useAppStore().rightPanelCollapsed = true
        }
        return
      }
      let active = normalized.activeWorkspaceId
        ? workspaces.value.find((w) => w.id === normalized.activeWorkspaceId) ?? null
        : null
      if (!active && workspaces.value[0]) {
        const candidate = workspaces.value[0]
        try {
          const switched = await rpc.call<WorkspaceInfo>('fs.switchWorkspace', {
            workspaceId: candidate.id,
          })
          if (switched?.path) {
            active = switched
          }
        } catch {
          resetWorkspaceScopedState('')
          activeWorkspace.value = null
          currentDirPath.value = ''
          if (openTabs.value.length === 0) {
            useAppStore().rightPanelCollapsed = true
          }
          return
        }
      }
      if (active) {
        resetWorkspaceScopedState(active.path)
        activeWorkspace.value = active
        currentDirPath.value = active.path
        await loadDir(active.path)
        await refreshWorkspaceMetadata(active.path)
        await syncOpenWorkspaceTabsWithLsp(active.path)
      } else {
        resetWorkspaceScopedState('')
        activeWorkspace.value = null
        currentDirPath.value = ''
        if (openTabs.value.length === 0) {
          useAppStore().rightPanelCollapsed = true
        }
      }
    } catch {
      // Ignore if backend has no workspaces yet
    }
  }

  function clearActiveWorkspace(collapseRightPanel = true): void {
    writePreferTemporaryMode(true)
    resetWorkspaceScopedState('')
    activeWorkspace.value = null
    currentDirPath.value = ''
    expandedDirs.value = new Set()
    loadingDirs.value = new Set()
    selectedTreePath.value = ''
    if (collapseRightPanel && openTabs.value.length === 0) {
      useAppStore().rightPanelCollapsed = true
    }
  }

  async function selectWorkspaceFolder(): Promise<void> {
    init()
    try {
      const ws = await rpc.call<WorkspaceInfo | null>('fs.selectWorkspace')
      if (!ws?.path) return
      writePreferTemporaryMode(false)
      resetWorkspaceScopedState(ws.path)
      activeWorkspace.value = ws
      if (!workspaces.value.some((w) => w.id === ws.id || w.path === ws.path)) {
        workspaces.value = [ws, ...workspaces.value]
      }
      currentDirPath.value = ws.path
      expandedDirs.value = new Set()
      loadingDirs.value = new Set()
      selectedTreePath.value = ''
      treeEntries.value = {}
      useChatStore().bindActiveSessionWorkspace(ws.id)
      await loadDir(ws.path)
      await refreshWorkspaceMetadata(ws.path)
      await syncOpenWorkspaceTabsWithLsp(ws.path)
      useAppStore().rightPanelCollapsed = false
    } catch (err) {
      useAppStore().showToast(err instanceof Error ? err.message : '打开工作区失败')
    }
  }

  async function switchWorkspace(workspaceId: string): Promise<void> {
    try {
      const ws = await rpc.call<WorkspaceInfo>('fs.switchWorkspace', { workspaceId })
      if (ws?.path) {
        writePreferTemporaryMode(false)
        resetWorkspaceScopedState(ws.path)
        activeWorkspace.value = ws
        currentDirPath.value = ws.path
        expandedDirs.value = new Set()
        loadingDirs.value = new Set()
        selectedTreePath.value = ''
        treeEntries.value = {}
        useChatStore().bindActiveSessionWorkspace(ws.id)
        await loadDir(ws.path)
        await refreshWorkspaceMetadata(ws.path)
        await syncOpenWorkspaceTabsWithLsp(ws.path)
      }
    } catch (err) {
      useAppStore().showToast(err instanceof Error ? err.message : '切换工作区失败')
    }
  }

  async function loadDir(dirPath: string): Promise<FsEntry[]> {
    if (!dirPath || !activeWorkspace.value?.path) return []
    const isRoot = dirPath === activeWorkspace.value?.path
    if (isRoot) {
      loadingTree.value = true
    }
    const nextLoading = new Set(loadingDirs.value)
    nextLoading.add(dirPath)
    loadingDirs.value = nextLoading
    try {
      const res = await rpc.call<{ entries?: FsEntry[] } | FsEntry[]>('fs.listDir', { path: dirPath })
      const sorted = normalizeListDirEntries(res, activeWorkspace.value?.path)
      treeEntries.value = { ...treeEntries.value, [dirPath]: sorted }
      return sorted
    } catch (err) {
      useAppStore().showToast(err instanceof Error ? err.message : '读取目录失败')
      return treeEntries.value[dirPath] ?? []
    } finally {
      const afterLoading = new Set(loadingDirs.value)
      afterLoading.delete(dirPath)
      loadingDirs.value = afterLoading
      if (isRoot) {
        loadingTree.value = false
      }
    }
  }

  async function refreshTree(): Promise<void> {
    if (!activeWorkspace.value?.path) return
    await loadDir(activeWorkspace.value.path)
    for (const dir of expandedDirs.value) {
      await loadDir(dir)
    }
  }

  async function toggleDir(entry: FsEntry): Promise<void> {
    const dirPath = resolveFsEntryPath(entry)
    if (!dirPath) return
    selectedTreePath.value = dirPath
    const next = new Set(expandedDirs.value)
    if (next.has(dirPath)) {
      next.delete(dirPath)
      expandedDirs.value = next
    } else {
      next.add(dirPath)
      expandedDirs.value = next
      if (!treeEntries.value[dirPath]) {
        await loadDir(dirPath)
      }
    }
  }

  function isLanguageActiveInLsp(language?: string | null): boolean {
    if (!language) return false
    const lower = language.toLowerCase()
    return activeLspLanguages.value.some((l) => l.toLowerCase() === lower)
  }

  async function syncTabWithLsp(tab: FilePreviewTab, taskVersion?: number): Promise<void> {
    if ((tab.tabKind !== 'code' && tab.tabKind !== 'markdown') || tab.grantToken) {
      return
    }
    const epochAtStart = workspaceEpoch
    const wsPathAtStart = activeWorkspace.value?.path ?? ''
    const pathSnapshot = tab.path
    const pathKey = normalizePathKey(pathSnapshot)
    const entryTabToken = getTabInstanceToken(tab)
    const runnerVersionAtEntry = taskVersion ?? tabTaskRunner.getVersion(tab.id)

    const isRunnerStale = (): boolean => {
      if (taskVersion !== undefined) {
        return tabTaskRunner.isStale(tab.id, taskVersion)
      }
      return tabTaskRunner.getVersion(tab.id) !== runnerVersionAtEntry
    }

    const isTrustRevokedForWorkspace = (): boolean => {
      const trust = workspaceTrust.value
      if (!trust || trust.isTrusted) return false
      if (!wsPathAtStart) return true
      return (
        isSameWorkspacePath(wsPathAtStart, trust.workspacePath) ||
        isSameWorkspacePath(wsPathAtStart, trust.canonicalPath)
      )
    }

    const isTabStillOpenInWorkspace = (): boolean => {
      if (epochAtStart !== workspaceEpoch) return false
      if (
        wsPathAtStart &&
        activeWorkspace.value?.path &&
        normalizePathKey(activeWorkspace.value.path) !== normalizePathKey(wsPathAtStart)
      ) {
        return false
      }
      if (isTrustRevokedForWorkspace()) return false
      return openTabs.value.some(
        (t) =>
          getTabInstanceToken(t) === entryTabToken &&
          (t.tabKind === 'code' || t.tabKind === 'markdown') &&
          !t.grantToken,
      )
    }

    const isStillCurrent = (): boolean => {
      if (!isTabStillOpenInWorkspace()) return false
      return !isRunnerStale()
    }

    const flushDidChangeIfNeeded = async (): Promise<void> => {
      const currentVersion = tab.version
      const currentText = tab.content
      const lastSynced = lastSyncedLspState.get(tab)
      if (
        lastSynced &&
        lastSynced.version === currentVersion &&
        lastSynced.text === currentText
      ) {
        return
      }
      lastSyncedLspState.set(tab, { version: currentVersion, text: currentText })
      try {
        await rpc.callShort<LspDocumentSyncResult>('lsp.didChange', {
          path: pathSnapshot,
          text: currentText,
          version: currentVersion,
          languageId: tab.language ?? null,
        })
      } catch {
        // Non-fatal if LSP sync fails
      }
    }

    while (tab.lspOpening === true || inFlightDidOpens.has(pathKey)) {
      const existingPromise = inFlightDidOpens.get(pathKey)
      if (!existingPromise) break
      try {
        await existingPromise
      } catch {
        // Non-fatal if concurrent didOpen failed
      }
      if (!isStillCurrent()) return
      if (tab.lspOpened === true) {
        await flushDidChangeIfNeeded()
        return
      }
    }

    if (!isStillCurrent()) return

    if (tab.lspOpened === true) {
      await flushDidChangeIfNeeded()
      return
    }

    const versionSnapshot = tab.version
    const textSnapshot = tab.content
    const languageSnapshot = tab.language ?? null

    tab.lspOpening = true
    let didOpenPromise: Promise<boolean> | null = null
    didOpenPromise = (async (): Promise<boolean> => {
      let openedOnBackend = false
      try {
        const syncRes = await rpc.call<LspDocumentSyncResult>('lsp.didOpen', {
          path: pathSnapshot,
          languageId: languageSnapshot,
          text: textSnapshot,
          version: versionSnapshot,
        })

        const accepted = Boolean(syncRes) && syncRes.accepted !== false
        openedOnBackend = accepted

        if (!isTabStillOpenInWorkspace()) {
          if (accepted) {
            const sameWorkspace =
              epochAtStart === workspaceEpoch &&
              (!wsPathAtStart ||
                !activeWorkspace.value?.path ||
                normalizePathKey(activeWorkspace.value.path) === normalizePathKey(wsPathAtStart))
            const hasSurvivingOwner =
              sameWorkspace &&
              openTabs.value.some(
                (t) =>
                  (t.tabKind === 'code' || t.tabKind === 'markdown') &&
                  !t.grantToken &&
                  t.lspOpened === true &&
                  normalizePathKey(t.path) === pathKey,
              )
            if (sameWorkspace && !hasSurvivingOwner) {
              try {
                await rpc.call<LspDocumentCloseResult>('lsp.didClose', {
                  path: pathSnapshot,
                })
              } catch {
                // Non-fatal if LSP close compensation fails
              }
            }
          }
          tab.lspOpening = false
          return false
        }

        tab.lspOpening = false
        if (!accepted) {
          return false
        }

        tab.lspOpened = true
        lastSyncedLspState.set(tab, { version: versionSnapshot, text: textSnapshot })

        if (tab.version > versionSnapshot || tab.content !== textSnapshot) {
          await flushDidChangeIfNeeded()
        }

        if (syncRes?.accepted === true || syncRes?.diagnosticsPending === true) {
          await refreshLspStatus(wsPathAtStart)
          if (!isTabStillOpenInWorkspace()) return false
          syncTabsActiveLsp()
          const lastSynced = lastSyncedLspState.get(tab)
          if (
            !lastSynced ||
            tab.version > lastSynced.version ||
            tab.content !== lastSynced.text
          ) {
            await flushDidChangeIfNeeded()
          }
        }

        return true
      } catch {
        tab.lspOpening = false
        return openedOnBackend && isTabStillOpenInWorkspace()
      } finally {
        if (inFlightDidOpens.get(pathKey) === didOpenPromise) {
          inFlightDidOpens.delete(pathKey)
        }
      }
    })()

    inFlightDidOpens.set(pathKey, didOpenPromise)
    await didOpenPromise
  }

  function computeWorkspaceRelativePath(filePath: string, fallback?: string): string {
    const wsRoot = activeWorkspace.value?.path
    if (wsRoot) {
      const rootClean = wsRoot.replace(/[/\\]+$/, '')
      const fileNorm = filePath.replace(/\\/g, '/')
      const rootNorm = rootClean.replace(/\\/g, '/')
      if (fileNorm.toLowerCase().startsWith(`${rootNorm.toLowerCase()}/`)) {
        const rel = fileNorm.slice(rootNorm.length + 1)
        if (rel) return rel
      }
    }
    return fallback || filePath
  }

  function findCachedTreeEntry(cleanNorm: string, baseName: string): FsEntry | null {
    const wantSuffix = `/${cleanNorm.toLowerCase()}`
    const wantExact = cleanNorm.toLowerCase()
    const wantBase = baseName.toLowerCase()
    let baseMatch: FsEntry | null = null

    for (const entries of Object.values(treeEntries.value)) {
      for (const item of entries) {
        if (item.isDirectory) continue
        const relNorm = (item.relativePath || item.path || item.name).replace(/\\/g, '/').toLowerCase()
        if (relNorm === wantExact || relNorm.endsWith(wantSuffix)) {
          return item
        }
        if (!baseMatch && item.name.toLowerCase() === wantBase) {
          baseMatch = item
        }
      }
    }
    return baseMatch
  }

  let nextTargetRequestToken = 1

  async function openFileTab(
    entry: Pick<FsEntry, 'name' | 'path' | 'relativePath'> & { fullPath?: string },
    options?: { grantToken?: string | null; line?: number | null; column?: number | null },
  ): Promise<void> {
    init()
    const filePath = resolveFsEntryPath(entry)
    if (!filePath) return
    selectedTreePath.value = filePath
    const targetKey = normalizePathKey(filePath)
    const cleanRelativePath = computeWorkspaceRelativePath(filePath, entry.relativePath || entry.name)
    const existing = openTabs.value.find(
      (t) => t.tabKind !== 'diff' && normalizePathKey(t.path) === targetKey,
    )

    if (existing) {
      if (options?.grantToken) {
        existing.grantToken = options.grantToken
        existing.activeLsp = false
      }
      if (options?.line && options.line > 0) {
        existing.targetLine = options.line
        existing.targetColumn = options.column && options.column > 0 ? options.column : 1
        existing.targetRequestToken = nextTargetRequestToken++
      }
      activeTabId.value = existing.id
      useAppStore().rightPanelCollapsed = false
      if (!existing.isDirty && !existing.etag) {
        await reloadFileTab(existing)
      }
      return
    }

    const kind = inferTabKind(filePath)
    const language = inferLanguage(filePath)
    const supportsLsp = (kind === 'code' || kind === 'markdown') && !options?.grantToken
    const rawTab: FilePreviewTab = {
      id: filePath,
      title: entry.name,
      path: filePath,
      relativePath: cleanRelativePath,
      content: '',
      language,
      loading: true,
      isDirty: false,
      etag: null,
      lastSavedEtag: null,
      tabKind: kind,
      version: 1,
      hasConflict: false,
      conflictDiskEtag: null,
      diagnostics: [],
      activeLsp: supportsLsp && isLanguageActiveInLsp(language),
      lspOpened: false,
      lspOpening: false,
      grantToken: options?.grantToken ?? null,
      targetLine: options?.line && options.line > 0 ? options.line : null,
      targetColumn: options?.line && options.line > 0 ? (options.column && options.column > 0 ? options.column : 1) : null,
      targetRequestToken: options?.line && options.line > 0 ? nextTargetRequestToken++ : 0,
    }
    getTabInstanceToken(rawTab)

    openTabs.value = [...openTabs.value, rawTab]
    // Always operate on the reactive Proxy stored inside openTabs.value so mutations trigger Vue 3 effects
    const tab = openTabs.value.find((t) => t.id === rawTab.id) ?? rawTab
    activeTabId.value = tab.id
    useAppStore().rightPanelCollapsed = false

    await activeSwitchGuard.run(async (switchCtx) => {
      await reloadFileTab(tab)
      if (switchCtx.isStale()) return
    })
  }

  async function reloadFileTab(
    inputTab: FilePreviewTab,
    options?: { preserveContentOnReload?: boolean; discardDirty?: boolean },
  ): Promise<void> {
    const tab = openTabs.value.find((t) => t.id === inputTab.id) ?? inputTab
    if (tab.tabKind === 'diff') return

    const hasExistingContent = Boolean(tab.etag || tab.content)
    const preserve = options?.preserveContentOnReload ?? hasExistingContent
    if (!preserve) {
      tab.loading = true
    }
    tab.error = undefined

    try {
      const result = await tabTaskRunner.run(tab.id, async (ctx) => {
        if (tab.tabKind === 'office') {
          const readRes = await rpc.call<FsReadResult>(
            'fs.readFile',
            { path: tab.path, grantToken: tab.grantToken ?? undefined },
            { signal: ctx.signal },
          )
          return { kind: 'office' as const, readRes }
        }

        try {
          const openRes = await rpc.call<EditorOpenResult>(
            'editor.openFile',
            { path: tab.path, grantToken: tab.grantToken ?? undefined },
            { signal: ctx.signal },
          )
          return { kind: 'editor' as const, openRes }
        } catch (err) {
          const errCode = (err as { code?: string })?.code
          if (errCode === 'OFFICE_FILE_UNSUPPORTED' || errCode === 'METHOD_NOT_FOUND') {
            const readRes = await rpc.call<FsReadResult>(
              'fs.readFile',
              { path: tab.path, grantToken: tab.grantToken ?? undefined },
              { signal: ctx.signal },
            )
            return {
              kind: errCode === 'OFFICE_FILE_UNSUPPORTED' ? ('office' as const) : ('fallback-read' as const),
              readRes,
            }
          }
          throw err
        }
      })

      if (!result.ok) {
        return
      }

      if (result.value.kind === 'editor') {
        const res = result.value.openRes
        const supportsLsp = (tab.tabKind === 'code' || tab.tabKind === 'markdown') && !tab.grantToken
        if (tab.isDirty && !options?.discardDirty) {
          const diskEtag = res?.etag ?? null
          if (diskEtag !== (tab.lastSavedEtag ?? null)) {
            tab.hasConflict = true
            tab.conflictDiskEtag = diskEtag
          }
          tab.activeLsp = supportsLsp && isLanguageActiveInLsp(tab.language)
          tab.loading = false
          if (supportsLsp && !tab.lspOpened) {
            await syncTabWithLsp(tab, result.version)
          }
          return
        }

        const wasDirty = tab.isDirty
        tab.content = res?.content ?? ''
        tab.language = res?.language || inferLanguage(tab.path)
        tab.encoding = res?.encoding || 'utf-8'
        tab.hasBom = Boolean(res?.hasBom)
        tab.eol = res?.eol || '\n'
        tab.etag = res?.etag ?? null
        tab.lastSavedEtag = res?.etag ?? null
        tab.isDirty = false
        tab.hasConflict = false
        tab.conflictDiskEtag = null
        tab.activeLsp = supportsLsp && isLanguageActiveInLsp(tab.language)
        if (tab.version < 1) tab.version = 1
        else if (hasExistingContent || wasDirty) tab.version += 1

        tab.loading = false

        if (supportsLsp) {
          await syncTabWithLsp(tab, result.version)
        }
      } else {
        const res = result.value.readRes
        if (result.value.kind === 'office') {
          tab.tabKind = 'office'
        }
        if (tab.isDirty && !options?.discardDirty) {
          tab.loading = false
          return
        }
        tab.content = res?.content ?? ''
        tab.language = res?.language || inferLanguage(tab.path)
        tab.encoding = res?.encoding || 'utf-8'
        tab.isDirty = false
        tab.hasConflict = false
        tab.conflictDiskEtag = null
        tab.activeLsp = false
        tab.lspOpened = false
        tab.lspOpening = false
      }
    } catch (err) {
      if (!isAbortLikeError(err)) {
        tab.error = err instanceof Error ? err.message : '读取文件失败'
      }
    } finally {
      tab.loading = false
    }
  }

  async function reloadTabFromDisk(
    tabId: string,
    options?: { discardDirty?: boolean },
  ): Promise<void> {
    const tab = openTabs.value.find((t) => t.id === tabId)
    if (!tab || tab.tabKind === 'diff') return
    await reloadFileTab(tab, {
      preserveContentOnReload: true,
      discardDirty: options?.discardDirty,
    })
  }

  function updateTabContent(tabId: string, nextContent: string): void {
    const tab = openTabs.value.find((t) => t.id === tabId)
    if (!tab || tab.tabKind === 'diff' || tab.tabKind === 'office') return
    if (tab.content === nextContent) return
    tab.content = nextContent
    tab.isDirty = true
    tab.version += 1

    if (tab.lspOpened === true && !tab.grantToken && workspaceTrust.value?.isTrusted !== false) {
      lastSyncedLspState.set(tab, { version: tab.version, text: nextContent })
      void rpc
        .callShort('lsp.didChange', {
          path: tab.path,
          text: nextContent,
          version: tab.version,
          languageId: tab.language,
        })
        .catch(() => {})
    }
  }

  async function saveTab(
    tabId: string,
    options?: { forceOverwrite?: boolean },
  ): Promise<boolean> {
    const tab = openTabs.value.find((t) => t.id === tabId)
    if (!tab || tab.tabKind === 'diff' || tab.tabKind === 'office') return false

    const expectedEtag = options?.forceOverwrite
      ? undefined
      : (tab.lastSavedEtag ?? tab.etag ?? undefined)

    try {
      const res = await rpc.call<EditorSaveResult>('editor.saveFile', {
        path: tab.path,
        content: tab.content,
        encoding: tab.encoding,
        hasBom: tab.hasBom,
        eol: tab.eol,
        expectedEtag,
        source: 'user_save',
        grantToken: tab.grantToken ?? undefined,
      })

      tab.etag = res?.etag ?? tab.etag ?? null
      tab.lastSavedEtag = res?.etag ?? tab.etag ?? null
      if (res?.encoding) tab.encoding = res.encoding
      if (res?.hasBom !== undefined) tab.hasBom = res.hasBom
      if (res?.eol) tab.eol = res.eol
      tab.isDirty = false
      tab.hasConflict = false
      tab.conflictDiskEtag = null
      tab.error = undefined
      useAppStore().showToast(`已保存 ${tab.title}`)
      return true
    } catch (err) {
      const errCode = (err as { code?: string })?.code
      if (errCode === 'FILE_CONFLICT') {
        tab.hasConflict = true
        useAppStore().showToast(`${tab.title} 已被磁盘外部修改，请先处理冲突`)
      } else {
        useAppStore().showToast(err instanceof Error ? err.message : '保存文件失败')
      }
      return false
    }
  }

  async function openDiffPreviewTab(
    filePath: string,
    snapshotId?: string | null,
    grantToken?: string | null,
  ): Promise<FilePreviewTab | null> {
    init()
    if (!filePath) return null
    const diffId = `diff::${filePath}::${snapshotId || 'latest'}`
    const fileName = filePath.split(/[\\/]/).pop() || filePath
    let tab = openTabs.value.find((t) => t.id === diffId)
    if (!tab) {
      const rawDiffTab: FilePreviewTab = {
        id: diffId,
        title: `${fileName} (Diff)`,
        path: filePath,
        relativePath: fileName,
        content: '',
        language: inferLanguage(filePath),
        loading: true,
        isDirty: false,
        tabKind: 'diff',
        version: 1,
        diffPreview: null,
        grantToken: grantToken ?? null,
      }
      openTabs.value = [...openTabs.value, rawDiffTab]
      tab = openTabs.value.find((t) => t.id === diffId) ?? rawDiffTab
    } else {
      tab.loading = !tab.diffPreview
      tab.error = undefined
    }

    activeTabId.value = tab.id
    useAppStore().rightPanelCollapsed = false

    try {
      const res = await tabTaskRunner.run(diffId, async (ctx) => {
        return await rpc.call<EditorDiffPreviewResult>(
          'editor.getDiffPreview',
          {
            path: filePath,
            snapshotId: snapshotId ?? null,
            grantToken: grantToken ?? null,
          },
          { signal: ctx.signal },
        )
      })

      if (!res.ok) {
        return tab
      }

      const preview = res.value
      tab.diffPreview = preview
      tab.content = preview?.currentContent ?? ''
      tab.language = inferLanguage(preview?.path || filePath)
      tab.encoding = preview?.encodingName || 'utf-8'
      tab.error = undefined
    } catch (err) {
      if (!isAbortLikeError(err)) {
        tab.error = err instanceof Error ? err.message : '加载 Diff 预览失败'
      }
    } finally {
      tab.loading = false
    }
    return tab
  }

  async function reconcileTabsWithStat(targetTabs: FilePreviewTab[]): Promise<void> {
    const fileTabs = targetTabs.filter((t) => t.tabKind !== 'diff' && Boolean(t.path))
    if (fileTabs.length === 0) return

    const paths = fileTabs.map((t) => t.path)
    const grantTokens: Record<string, string> = {}
    let hasGrantTokens = false
    for (const tab of fileTabs) {
      if (tab.grantToken) {
        grantTokens[tab.path] = tab.grantToken
        hasGrantTokens = true
      }
    }

    try {
      const statRes = await rpc.call<EditorStatResult>('editor.stat', {
        paths,
        grantTokens: hasGrantTokens ? grantTokens : undefined,
      })
      const items = statRes?.items ?? []
      const byPath = new Map(items.map((item) => [normalizePathKey(item.path), item]))

      for (const tab of fileTabs) {
        const stat = byPath.get(normalizePathKey(tab.path))
        if (!stat) continue

        if (!stat.exists) {
          if (tab.isDirty) {
            tab.hasConflict = true
            tab.conflictDiskEtag = null
          } else {
            tab.error = '文件已在磁盘上被删除或移动'
          }
          continue
        }

        const baselineEtag = tab.lastSavedEtag ?? tab.etag
        if (stat.etag && baselineEtag && stat.etag === baselineEtag) {
          // Self-echo suppression: disk ETag matches our last saved/loaded ETag
          continue
        }

        if (tab.isDirty) {
          tab.hasConflict = true
          tab.conflictDiskEtag = stat.etag ?? null
        } else {
          await reloadFileTab(tab, { preserveContentOnReload: true })
        }
      }
    } catch {
      // Non-fatal if stat fails in disconnected preview
    }
  }

  const fsChangeCoalescer = createFsChangeCoalescer({
    schedule: (callback, delayMs) => setTimeout(callback, delayMs),
    cancel: (handle) => {
      clearTimeout(handle as ReturnType<typeof setTimeout>)
    },
    onFlush: async (batch) => {
      await refreshTree()
      const fileTabs = openTabs.value.filter((t) => t.tabKind !== 'diff')
      if (fileTabs.length === 0) return

      if (batch.reconcileAll) {
        await reconcileTabsWithStat(fileTabs)
        return
      }

      const wsPath = batch.workspacePath || activeWorkspace.value?.path
      const affectedTabs = fileTabs.filter((tab) =>
        batch.changedPaths.some((cp) => doesTabMatchChangedPath(tab, cp, wsPath)),
      )
      if (affectedTabs.length > 0) {
        await reconcileTabsWithStat(affectedTabs)
      }
    },
  })

  function handleFsChanged(payload?: FsChangedPayload): Promise<void> {
    return fsChangeCoalescer.push({
      changedPaths: payload?.changedPaths,
      overflow: payload?.kind === 'overflow',
      workspacePath: payload?.workspacePath,
    })
  }

  function closeTab(tabId: string): void {
    const idx = openTabs.value.findIndex((t) => t.id === tabId)
    if (idx === -1) return
    const closedTab = openTabs.value[idx]
    tabTaskRunner.cancel(tabId)
    openTabs.value = openTabs.value.filter((t) => t.id !== tabId)
    if (activeTabId.value === tabId) {
      const fallback = openTabs.value[idx - 1] ?? openTabs.value[0]
      activeTabId.value = fallback ? fallback.id : '__files__'
    }

    if (
      (closedTab.tabKind === 'code' || closedTab.tabKind === 'markdown') &&
      !closedTab.grantToken &&
      closedTab.lspOpened === true
    ) {
      const closedKey = normalizePathKey(closedTab.path)
      const stillOpen = openTabs.value.some(
        (t) =>
          (t.tabKind === 'code' || t.tabKind === 'markdown') &&
          !t.grantToken &&
          t.lspOpened === true &&
          normalizePathKey(t.path) === closedKey,
      )
      if (!stillOpen) {
        void rpc
          .call<LspDocumentCloseResult>('lsp.didClose', {
            path: closedTab.path,
          })
          .catch(() => {})
      }
    }
    lastSyncedLspState.delete(closedTab)
  }

  async function refreshAll(): Promise<void> {
    await refreshTree()
    await reconcileTabsWithStat(openTabs.value.filter((t) => t.tabKind !== 'diff'))
  }

  async function openFileFromChat(
    rawInput: string,
    options?: { line?: number | null; column?: number | null },
  ): Promise<void> {
    init()
    const trimmed = rawInput.trim()
    if (!trimmed) return

    let cleaned = trimmed
    if (/^file:\/\//i.test(cleaned)) {
      try {
        cleaned = decodeURIComponent(cleaned.replace(/^file:\/\/\/?/i, ''))
      } catch {
        cleaned = cleaned.replace(/^file:\/\/\/?/i, '')
      }
      cleaned = /^[a-zA-Z]:/.test(cleaned) ? cleaned : `/${cleaned}`
    }

    const cleanNorm = cleaned.replace(/\\/g, '/').replace(/^\.\//, '')
    const baseName = cleanNorm.split('/').pop() || cleanNorm
    const isAbs = /^[a-zA-Z]:\//.test(cleanNorm) || cleanNorm.startsWith('/')

    // 1. Reuse already-open tab if exact path, suffix, or bare-filename matches
    const cleanKey = normalizePathKey(cleaned)
    const wantSuffix = `/${cleanNorm.toLowerCase()}`
    const wantExactLower = cleanNorm.toLowerCase()
    const wantBaseLower = baseName.toLowerCase()

    const openMatch =
      openTabs.value.find((t) => t.tabKind !== 'diff' && normalizePathKey(t.path) === cleanKey) ||
      openTabs.value.find((t) => {
        if (t.tabKind === 'diff') return false
        const rel = (t.relativePath || t.path).replace(/\\/g, '/').toLowerCase()
        return rel === wantExactLower || rel.endsWith(wantSuffix)
      }) ||
      (!cleanNorm.includes('/')
        ? openTabs.value.find((t) => t.tabKind !== 'diff' && t.title.toLowerCase() === wantBaseLower)
        : undefined)

    if (openMatch) {
      await openFileTab(
        { name: openMatch.title, path: openMatch.path, relativePath: openMatch.relativePath },
        options,
      )
      return
    }

    // 2. Absolute path -> open directly (relativePath auto-computed if inside activeWorkspace)
    if (isAbs) {
      await openFileTab(
        {
          name: baseName,
          path: cleaned,
          relativePath: computeWorkspaceRelativePath(cleaned, baseName),
        },
        options,
      )
      return
    }

    // 3. Relative / bare filename inside active workspace -> resolve via stat, tree cache, or fs.findFiles
    const wsRoot = activeWorkspace.value?.path
    if (!wsRoot) {
      useAppStore().showToast('请先打开工作区或使用完整文件路径')
      return
    }

    if (cleanNorm.includes('/')) {
      const candidatePath = `${wsRoot.replace(/[/\\]+$/, '')}/${cleanNorm}`
      try {
        const stat = await rpc.call<EditorStatResult>('editor.stat', { paths: [candidatePath] })
        if (stat.items?.[0]?.exists) {
          await openFileTab(
            { name: baseName, path: candidatePath, relativePath: cleanNorm },
            options,
          )
          return
        }
      } catch {
        // Fall through to tree / findFiles lookup
      }
    }

    const cached = findCachedTreeEntry(cleanNorm, baseName)
    if (cached) {
      await openFileTab(cached, options)
      return
    }

    const matches = await findFiles(baseName)
    if (matches.length > 0) {
      const best =
        matches.find((m) => (m.relativePath || '').replace(/\\/g, '/').toLowerCase() === wantExactLower) ||
        matches.find((m) => (m.relativePath || '').replace(/\\/g, '/').toLowerCase().endsWith(wantSuffix)) ||
        matches.find((m) => m.name.toLowerCase() === wantBaseLower) ||
        matches[0]
      if (best) {
        await openFileTab(best, options)
        return
      }
    }

    useAppStore().showToast(`未在当前工作区找到文件：${baseName}`)
  }

  async function findFiles(query: string): Promise<FsEntry[]> {
    try {
      const res = await rpc.call<{ files?: Array<string | FsEntry> } | Array<string | FsEntry>>('fs.findFiles', {
        query,
        maxResults: 12,
      })
      return normalizeFindFilesResult(res, activeWorkspace.value?.path)
    } catch {
      return []
    }
  }

  async function openInExplorer(targetPath?: string): Promise<void> {
    const pathToOpen = targetPath || activeFileTab.value?.path || activeWorkspace.value?.path
    if (!pathToOpen) return
    await rpc.call('fs.openInExplorer', { path: pathToOpen }).catch(() => {})
  }

  async function revealWorkspace(workspaceId: string): Promise<void> {
    if (!workspaceId) return
    try {
      await rpc.call('fs.revealWorkspace', { workspaceId })
    } catch (err) {
      useAppStore().showToast(`无法打开目录：${err instanceof Error ? err.message : String(err)}`)
    }
  }

  async function deleteWorkspace(workspaceId: string): Promise<boolean> {
    if (!workspaceId) return false
    const res = await rpc.call<{ deleted?: boolean }>('fs.deleteWorkspace', { workspaceId })
    if (res?.deleted) {
      if (activeWorkspace.value?.id === workspaceId) {
        clearActiveWorkspace(true)
      }
      workspaces.value = workspaces.value.filter((w) => w.id !== workspaceId)
      return true
    }
    return false
  }

  function dispose(): void {
    fsChangeCoalescer.dispose()
    tabTaskRunner.dispose()
    activeSwitchGuard.dispose()
    inFlightDidOpens.clear()
    for (const off of unsubEvents.splice(0, unsubEvents.length)) {
      off()
    }
    initialized = false
  }

  return {
    workspaces,
    activeWorkspace,
    currentDirPath,
    treeEntries,
    expandedDirs,
    loadingDirs,
    selectedTreePath,
    openTabs,
    activeTabId,
    activeFileTab,
    loadingTree,
    workspaceTrust,
    activeLspLanguages,
    init,
    loadWorkspaces,
    clearActiveWorkspace,
    selectWorkspaceFolder,
    switchWorkspace,
    loadDir,
    refreshTree,
    toggleDir,
    openFileTab,
    openFileFromChat,
    reloadFileTab,
    reloadTabFromDisk,
    updateTabContent,
    saveTab,
    openDiffPreviewTab,
    reconcileTabsWithStat,
    handleFsChanged,
    refreshLspStatus,
    trustActiveWorkspace,
    closeTab,
    refreshAll,
    findFiles,
    openInExplorer,
    revealWorkspace,
    deleteWorkspace,
    dispose,
  }
})
