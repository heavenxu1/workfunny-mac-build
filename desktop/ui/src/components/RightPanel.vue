<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, ref, watch } from 'vue'
import {
  AlertTriangle,
  ExternalLink,
  FileText,
  FolderOpen,
  FolderTree,
  GitCompare,
  Maximize2,
  Minimize2,
  RefreshCw,
  RotateCcw,
  Save,
  X,
  ZoomIn,
  ZoomOut,
} from 'lucide-vue-next'
import { rpc } from '@/bridge/rpc'
import type { LspDiagnosticItemDto } from '@/bridge/types'
import { useAppStore } from '@/stores/app'
import { useChatStore } from '@/stores/chat'
import { useWorkspaceStore, type FilePreviewTab } from '@/stores/workspace'
import { renderMarkdown } from '@/utils/markdown'
import { resolveFsEntryPath } from '@/utils/fsEntries'
import { hasActiveLspForLanguage } from '@/utils/monacoLanguageRouting'
import type { MonacoDiagnosticMarker } from './MonacoCodeEditor.vue'
import FileTreeNode from './FileTreeNode.vue'

const MonacoCodeEditor = defineAsyncComponent(() => import('./MonacoCodeEditor.vue'))
const MonacoDiffEditor = defineAsyncComponent(() => import('./MonacoDiffEditor.vue'))

const appStore = useAppStore()
const chatStore = useChatStore()
const workspaceStore = useWorkspaceStore()

const isDragging = ref(false)
const mdPreviewMode = ref<'rendered' | 'source'>('rendered')
const savingTab = ref(false)
const undoingDiff = ref(false)
const pendingCloseTabId = ref<string | null>(null)

const rootEntries = computed(() => {
  const rootPath = workspaceStore.activeWorkspace?.path
  return rootPath ? (workspaceStore.treeEntries[rootPath] ?? []) : []
})

const breadcrumbs = computed(() => {
  const p = workspaceStore.activeFileTab?.relativePath || workspaceStore.activeWorkspace?.name || ''
  return p ? p.split(/[\\/]/).filter(Boolean) : []
})

const pendingCloseTab = computed(() =>
  pendingCloseTabId.value
    ? workspaceStore.openTabs.find((t) => t.id === pendingCloseTabId.value) ?? null
    : null,
)

function getTabDiagnosticsCounts(tab: FilePreviewTab): { errors: number; warnings: number } {
  let errors = 0
  let warnings = 0
  for (const diag of tab.diagnostics ?? []) {
    if (diag.severity === 2) {
      warnings += 1
    } else if (diag.severity === 1) {
      errors += 1
    }
  }
  return { errors, warnings }
}

function toMonacoMarkers(diagnostics?: LspDiagnosticItemDto[]): MonacoDiagnosticMarker[] {
  if (!diagnostics || diagnostics.length === 0) return []
  return diagnostics.map((d) => {
    const severity: MonacoDiagnosticMarker['severity'] =
      d.severity === 2
        ? 'warning'
        : d.severity === 3
          ? 'info'
          : d.severity === 4
            ? 'hint'
            : 'error'
    return {
      startLineNumber: d.startLine,
      startColumn: d.startCharacter,
      endLineNumber: d.endLine,
      endColumn: d.endCharacter,
      message: d.message,
      severity,
      code: d.code ?? undefined,
      source: d.source ?? undefined,
    }
  })
}

function hasBackendLspForTab(tab: FilePreviewTab): boolean {
  return Boolean(
    tab.activeLsp || hasActiveLspForLanguage(tab.language, workspaceStore.activeLspLanguages),
  )
}

function isMonacoCodeVisible(tab: FilePreviewTab): boolean {
  if (tab.tabKind === 'code') return true
  if (tab.tabKind === 'markdown' && mdPreviewMode.value === 'source') return true
  return false
}

function formatEolLabel(eol?: string): string {
  if (eol === '\r\n') return 'CRLF'
  if (eol === '\r') return 'CR'
  return 'LF'
}

function onEditorFocused(focused: boolean): void {
  appStore.editorFocused = focused
}

async function handleSaveActiveTab(): Promise<void> {
  const tab = workspaceStore.activeFileTab
  if (!tab || savingTab.value) return
  savingTab.value = true
  try {
    await workspaceStore.saveTab(tab.id)
  } finally {
    savingTab.value = false
  }
}

function requestCloseTab(tab: FilePreviewTab): void {
  if (tab.isDirty) {
    pendingCloseTabId.value = tab.id
    workspaceStore.activeTabId = tab.id
    return
  }
  workspaceStore.closeTab(tab.id)
}

async function confirmSaveAndClose(): Promise<void> {
  const tab = pendingCloseTab.value
  if (!tab) return
  const ok = await workspaceStore.saveTab(tab.id)
  if (ok) {
    pendingCloseTabId.value = null
    workspaceStore.closeTab(tab.id)
  }
}

function confirmDiscardAndClose(): void {
  const tab = pendingCloseTab.value
  if (!tab) return
  pendingCloseTabId.value = null
  workspaceStore.closeTab(tab.id)
}

function notifySessionDiffHunkRevert(tab: FilePreviewTab): void {
  chatStore.queueDiffRevertReminder({
    path: tab.path,
    snapshotId: tab.diffPreview?.snapshotId ?? null,
    scope: 'hunk',
    containsUserEdits: Boolean(tab.diffPreview?.containsUserEdits),
  })
  appStore.showToast('已准备逐块撤回上下文提示（将在下次发送消息时附带给助手）')
}

async function revertDiffSnapshot(tab: FilePreviewTab): Promise<void> {
  const snapshotId = tab.diffPreview?.snapshotId
  if (!snapshotId || undoingDiff.value) return
  undoingDiff.value = true
  try {
    const res = await rpc.call<{ restored?: boolean; message?: string }>('fs.undoSnapshot', {
      snapshotId,
    })
    if (res?.restored) {
      chatStore.markSnapshotUndone(snapshotId)
      chatStore.queueDiffRevertReminder({
        path: tab.path,
        snapshotId,
        scope: 'file',
        containsUserEdits: Boolean(tab.diffPreview?.containsUserEdits),
        summary: res.message,
      })
      await workspaceStore.refreshAll()
      await workspaceStore.openDiffPreviewTab(tab.path, snapshotId, tab.grantToken)
    }
    appStore.showToast(res?.message || (res?.restored ? '已还原快照并通知会话' : '快照无法撤销'))
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '还原快照失败')
  } finally {
    undoingDiff.value = false
  }
}

function handleMarkdownPreviewClick(e: MouseEvent): void {
  const target = e.target as HTMLElement | null
  const anchor = target?.closest<HTMLAnchorElement>('a[href]')
  if (anchor && rpc.isWebView) {
    const href = anchor.getAttribute('href') || ''
    if (/^https?:\/\//i.test(href)) {
      e.preventDefault()
      void rpc.call('app.openExternal', { url: href }).catch(() => {})
    }
  }
}

let cleanupSplitterDrag: (() => void) | null = null

function onSplitterMouseDown(e: MouseEvent): void {
  if (e.button !== 0 || appStore.rightPanelCollapsed) return
  e.preventDefault()
  cleanupSplitterDrag?.()
  isDragging.value = true
  const startX = e.clientX
  const startWidth = appStore.rightPanelWidth
  let latestWidth = startWidth
  let rafId: number | null = null
  document.documentElement.classList.add('is-resizing-col')

  const applyFrame = () => {
    rafId = null
    appStore.setRightPanelWidth(latestWidth, false)
  }

  const onMove = (ev: MouseEvent) => {
    latestWidth = startWidth + (startX - ev.clientX)
    if (typeof requestAnimationFrame === 'function') {
      if (rafId === null) {
        rafId = requestAnimationFrame(applyFrame)
      }
    } else {
      appStore.setRightPanelWidth(latestWidth, false)
    }
  }
  const onUp = () => {
    if (rafId !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(rafId)
      rafId = null
    }
    appStore.setRightPanelWidth(latestWidth, true)
    isDragging.value = false
    document.documentElement.classList.remove('is-resizing-col')
    window.removeEventListener('mousemove', onMove)
    window.removeEventListener('mouseup', onUp)
    cleanupSplitterDrag = null
  }

  cleanupSplitterDrag = onUp
  window.addEventListener('mousemove', onMove)
  window.addEventListener('mouseup', onUp)
}

watch(
  () => [workspaceStore.activeTabId, workspaceStore.activeFileTab?.tabKind, mdPreviewMode.value] as const,
  ([tabId, kind, mode]) => {
    if (pendingCloseTabId.value && pendingCloseTabId.value !== tabId) {
      pendingCloseTabId.value = null
    }
    const inEditor =
      tabId !== '__files__' &&
      (kind === 'code' || kind === 'diff' || (kind === 'markdown' && mode === 'source'))
    if (!inEditor) {
      appStore.editorFocused = false
    }
  },
)

onBeforeUnmount(() => {
  cleanupSplitterDrag?.()
  appStore.editorFocused = false
})
</script>

<template>
  <div class="right-shell" :class="{ collapsed: appStore.rightPanelCollapsed, expanded: appStore.rightPanelExpanded && !appStore.rightPanelCollapsed }">
    <div
      v-if="!appStore.rightPanelCollapsed && !appStore.rightPanelExpanded"
      class="splitter"
      :class="{ dragging: isDragging }"
      title="拖拽调整工作区面板宽度"
      @mousedown="onSplitterMouseDown"
    />

    <aside
      class="right-panel"
      :class="{ dragging: isDragging }"
      :style="{ width: appStore.rightPanelCollapsed ? '0px' : appStore.rightPanelExpanded ? '100%' : `${appStore.rightPanelWidth}px` }"
    >
      <div class="right-panel-inner">
      <!-- Top Bar -->
      <div class="right-header">
        <div class="ws-selector">
          <FolderTree :size="14" class="header-icon" />
          <select
            v-if="workspaceStore.workspaces.length > 0"
            class="ws-select"
            :value="workspaceStore.activeWorkspace?.id || ''"
            @change="workspaceStore.switchWorkspace(($event.target as HTMLSelectElement).value)"
          >
            <option v-for="ws in workspaceStore.workspaces" :key="ws.id" :value="ws.id">
              {{ ws.name }}
            </option>
          </select>
          <span v-else class="ws-empty-label">工作区</span>
        </div>

        <div class="header-actions">
          <button type="button" class="hdr-btn" title="打开本地工作区" @click="workspaceStore.selectWorkspaceFolder()">
            <FolderOpen :size="14" />
          </button>
          <button
            type="button"
            class="hdr-btn"
            title="刷新"
            :disabled="!workspaceStore.activeWorkspace"
            @click="workspaceStore.refreshAll()"
          >
            <RefreshCw :size="13" :class="{ spin: workspaceStore.loadingTree }" />
          </button>
          <button
            type="button"
            class="hdr-btn"
            title="在资源管理器中打开"
            :disabled="!workspaceStore.activeWorkspace"
            @click="workspaceStore.openInExplorer()"
          >
            <ExternalLink :size="13" />
          </button>
          <button
            type="button"
            class="hdr-btn"
            title="缩小界面 (Ctrl+-)"
            @click="appStore.zoomOut()"
          >
            <ZoomOut :size="13" />
          </button>
          <button
            type="button"
            class="hdr-btn"
            title="放大界面 (Ctrl+=)"
            @click="appStore.zoomIn()"
          >
            <ZoomIn :size="13" />
          </button>
          <button
            type="button"
            class="hdr-btn"
            :class="{ active: appStore.rightPanelExpanded }"
            :title="appStore.rightPanelExpanded ? '还原分栏大小' : '最大化编辑器面板'"
            @click="appStore.toggleRightPanelExpanded()"
          >
            <Minimize2 v-if="appStore.rightPanelExpanded" :size="13" />
            <Maximize2 v-else :size="13" />
          </button>
        </div>
      </div>

      <!-- Breadcrumb -->
      <div v-if="breadcrumbs.length > 0" class="breadcrumb-bar">
        <span v-for="(seg, idx) in breadcrumbs" :key="`${idx}-${seg}`" class="crumb">
          <span v-if="idx > 0" class="crumb-sep">/</span>
          <span>{{ seg }}</span>
        </span>
      </div>

      <!-- Multi-Tab Bar -->
      <div class="tab-bar">
        <button
          type="button"
          class="panel-tab"
          :class="{ active: workspaceStore.activeTabId === '__files__' }"
          @click="workspaceStore.activeTabId = '__files__'"
        >
          <FolderTree :size="12" />
          <span>文件</span>
        </button>

        <div
          v-for="tab in workspaceStore.openTabs"
          :key="tab.id"
          role="tab"
          tabindex="0"
          :aria-selected="workspaceStore.activeTabId === tab.id"
          class="panel-tab"
          :class="{ active: workspaceStore.activeTabId === tab.id, dirty: tab.isDirty, conflict: tab.hasConflict }"
          :title="tab.relativePath"
          @click="workspaceStore.activeTabId = tab.id"
          @keydown.enter.self.prevent="workspaceStore.activeTabId = tab.id"
          @keydown.space.self.prevent="workspaceStore.activeTabId = tab.id"
        >
          <GitCompare v-if="tab.tabKind === 'diff'" :size="12" />
          <FileText v-else :size="12" />
          <span class="tab-title">{{ tab.title }}</span>
          <span v-if="tab.isDirty" class="tab-dirty-dot" title="存在未保存修改" aria-label="未保存">●</span>
          <span
            v-if="getTabDiagnosticsCounts(tab).errors > 0 || getTabDiagnosticsCounts(tab).warnings > 0"
            class="tab-diag-badge"
            :class="{ 'has-err': getTabDiagnosticsCounts(tab).errors > 0 }"
            :title="`错误 ${getTabDiagnosticsCounts(tab).errors} · 警告 ${getTabDiagnosticsCounts(tab).warnings}`"
          >
            <template v-if="getTabDiagnosticsCounts(tab).errors > 0">E{{ getTabDiagnosticsCounts(tab).errors }}</template>
            <template v-if="getTabDiagnosticsCounts(tab).warnings > 0">W{{ getTabDiagnosticsCounts(tab).warnings }}</template>
          </span>
          <button type="button" class="tab-close" @click.stop="requestCloseTab(tab)">
            <X :size="11" />
          </button>
        </div>
      </div>

      <!-- Dirty Tab Close Guard Bar -->
      <div v-if="pendingCloseTab" class="dirty-close-bar">
        <span>「{{ pendingCloseTab.title }}」有未保存修改，关闭前是否保存？</span>
        <div class="bar-actions">
          <button type="button" class="bar-btn primary" @click="confirmSaveAndClose">保存并关闭</button>
          <button type="button" class="bar-btn danger" @click="confirmDiscardAndClose">放弃修改</button>
          <button type="button" class="bar-btn" @click="pendingCloseTabId = null">取消</button>
        </div>
      </div>

      <!-- Tab Content -->
      <div class="right-body">
        <!-- Directory Tree Tab -->
        <template v-if="workspaceStore.activeTabId === '__files__'">
          <div v-if="!workspaceStore.activeWorkspace" class="empty-ws">
            <FolderOpen :size="28" class="empty-icon" />
            <p>尚未打开本地工作区目录</p>
            <button type="button" class="open-ws-btn" @click="workspaceStore.selectWorkspaceFolder()">
              打开工作区
            </button>
          </div>

          <div v-else class="tree-scroll" role="tree" aria-label="工作区文件树">
            <FileTreeNode
              v-for="entry in rootEntries"
              :key="resolveFsEntryPath(entry) || entry.name"
              :entry="entry"
              :depth="0"
            />
          </div>
        </template>

        <!-- File / Diff / Preview Tab -->
        <template v-else-if="workspaceStore.activeFileTab">
          <div v-if="workspaceStore.activeFileTab.loading" class="preview-skeleton" role="status" aria-label="正在读取文件…">
            <div class="skel-line w-45" />
            <div class="skel-line w-85" />
            <div class="skel-line w-70" />
            <div class="skel-line w-90" />
            <div class="skel-line w-60" />
            <span class="skel-caption">正在读取文件…</span>
          </div>
          <div v-else-if="workspaceStore.activeFileTab.error" class="preview-state err">
            {{ workspaceStore.activeFileTab.error }}
          </div>
          <template v-else>
            <!-- External Modification Conflict Banner -->
            <div v-if="workspaceStore.activeFileTab.hasConflict" class="conflict-bar">
              <div class="conflict-msg">
                <AlertTriangle :size="13" />
                <span>文件已在磁盘上被外部修改，当前未保存内容已保留。</span>
              </div>
              <div class="bar-actions">
                <button
                  type="button"
                  class="bar-btn"
                  @click="workspaceStore.reloadTabFromDisk(workspaceStore.activeFileTab.id, { discardDirty: true })"
                >
                  重新加载磁盘版本
                </button>
                <button
                  type="button"
                  class="bar-btn danger"
                  @click="workspaceStore.saveTab(workspaceStore.activeFileTab.id, { forceOverwrite: true })"
                >
                  强制覆盖保存
                </button>
              </div>
            </div>

            <!-- Diff Preview Tab -->
            <template v-if="workspaceStore.activeFileTab.tabKind === 'diff' && workspaceStore.activeFileTab.diffPreview">
              <div
                v-if="workspaceStore.activeFileTab.diffPreview.containsUserEdits"
                class="user-edits-warning-banner"
              >
                <AlertTriangle :size="13" />
                <span>含用户修改（逐块撤回前请确认，避免误删手动改动）</span>
              </div>

              <div class="editor-status-bar">
                <div class="status-left">
                  <span class="status-chip">Diff 对照</span>
                  <span v-if="workspaceStore.activeFileTab.diffPreview.snapshotId" class="status-chip mono">
                    #{{ workspaceStore.activeFileTab.diffPreview.snapshotId.slice(0, 8) }}
                  </span>
                </div>
                <div class="status-actions">
                  <button
                    type="button"
                    class="status-btn"
                    title="生成逐块撤回提示并附带给会话"
                    @click="notifySessionDiffHunkRevert(workspaceStore.activeFileTab)"
                  >
                    逐块撤回提示
                  </button>
                  <button
                    v-if="workspaceStore.activeFileTab.diffPreview.snapshotId"
                    type="button"
                    class="status-btn"
                    :disabled="undoingDiff"
                    @click="revertDiffSnapshot(workspaceStore.activeFileTab)"
                  >
                    <RotateCcw :size="11" />
                    <span>{{ undoingDiff ? '还原中…' : '整文件撤回' }}</span>
                  </button>
                </div>
              </div>

              <div class="monaco-host-wrap">
                <MonacoDiffEditor
                  :original-text="workspaceStore.activeFileTab.diffPreview.originalContent"
                  :modified-text="workspaceStore.activeFileTab.diffPreview.currentContent"
                  :language="workspaceStore.activeFileTab.language"
                  :contains-user-edits="workspaceStore.activeFileTab.diffPreview.containsUserEdits"
                  :original-path="workspaceStore.activeFileTab.path"
                  :modified-path="workspaceStore.activeFileTab.path"
                  :active-lsp-languages="workspaceStore.activeLspLanguages"
                  @editor-focused="onEditorFocused"
                />
              </div>
            </template>

            <!-- Office / Markdown / Code Tabs -->
            <template v-else>
              <div v-if="workspaceStore.activeFileTab.tabKind === 'markdown'" class="md-toolbar">
                <button
                  type="button"
                  class="md-mode-btn"
                  :class="{ active: mdPreviewMode === 'rendered' }"
                  @click="mdPreviewMode = 'rendered'"
                >
                  预览
                </button>
                <button
                  type="button"
                  class="md-mode-btn"
                  :class="{ active: mdPreviewMode === 'source' }"
                  @click="mdPreviewMode = 'source'"
                >
                  源码编辑
                </button>
              </div>

              <!-- Rendered Markdown / Office Markdown (DOMPurify Sanitized) -->
              <div
                v-if="
                  workspaceStore.activeFileTab.tabKind === 'office' ||
                  (workspaceStore.activeFileTab.tabKind === 'markdown' && mdPreviewMode === 'rendered')
                "
                class="md-preview markdown-body"
                @click="handleMarkdownPreviewClick"
                v-html="renderMarkdown(workspaceStore.activeFileTab.content)"
              />

              <!-- Lazy-loaded Monaco Code Editor -->
              <template v-else-if="isMonacoCodeVisible(workspaceStore.activeFileTab)">
                <div class="editor-status-bar">
                  <div class="status-left">
                    <span class="status-chip">{{ workspaceStore.activeFileTab.language }}</span>
                    <span class="status-chip">{{ workspaceStore.activeFileTab.encoding || 'utf-8' }}</span>
                    <span v-if="workspaceStore.activeFileTab.hasBom" class="status-chip">BOM</span>
                    <span class="status-chip">{{ formatEolLabel(workspaceStore.activeFileTab.eol) }}</span>
                    <span
                      v-if="getTabDiagnosticsCounts(workspaceStore.activeFileTab).errors > 0 || getTabDiagnosticsCounts(workspaceStore.activeFileTab).warnings > 0"
                      class="status-chip diag"
                    >
                      E{{ getTabDiagnosticsCounts(workspaceStore.activeFileTab).errors }}
                      / W{{ getTabDiagnosticsCounts(workspaceStore.activeFileTab).warnings }}
                    </span>
                  </div>
                  <div class="status-actions">
                    <button
                      type="button"
                      class="status-btn primary"
                      :disabled="!workspaceStore.activeFileTab.isDirty || savingTab"
                      title="保存文件 (Ctrl+S)"
                      @click="handleSaveActiveTab"
                    >
                      <Save :size="11" />
                      <span>{{ savingTab ? '保存中…' : workspaceStore.activeFileTab.isDirty ? '保存' : '已保存' }}</span>
                    </button>
                  </div>
                </div>

                <div class="monaco-host-wrap">
                  <MonacoCodeEditor
                    :model-value="workspaceStore.activeFileTab.content"
                    :path="workspaceStore.activeFileTab.path"
                    :language="workspaceStore.activeFileTab.language"
                    :active-lsp-languages="workspaceStore.activeLspLanguages"
                    :has-active-backend-lsp="hasBackendLspForTab(workspaceStore.activeFileTab)"
                    :diagnostics="toMonacoMarkers(workspaceStore.activeFileTab.diagnostics)"
                    @update:model-value="workspaceStore.updateTabContent(workspaceStore.activeFileTab.id, $event)"
                    @save="handleSaveActiveTab"
                    @editor-focused="onEditorFocused"
                  />
                </div>
              </template>
            </template>
          </template>
        </template>
      </div>
      </div>
    </aside>
  </div>
</template>

<style scoped>
.right-shell {
  display: flex;
  height: 100%;
  flex-shrink: 0;
}

.splitter {
  position: relative;
  width: 8px;
  margin-left: -4px;
  z-index: 12;
  cursor: col-resize;
  background: transparent;
}

.splitter::after {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  right: 0;
  width: 1px;
  background: var(--border-subtle);
  transition: width 0.14s ease, background-color 0.14s ease;
}

.splitter:hover::after,
.splitter.dragging::after {
  width: 2px;
  background: var(--accent);
}

.right-panel {
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--bg-right-panel);
  transition:
    width 200ms cubic-bezier(0.2, 0, 0, 1),
    opacity 160ms ease-out,
    background-color var(--dur-base) var(--ease-out-expo),
    border-color var(--dur-base) var(--ease-out-expo);
  overflow: hidden;
  contain: layout paint style;
}

.right-panel-inner {
  width: 100%;
  min-width: 240px;
  height: 100%;
  display: flex;
  flex-direction: column;
  transition: transform 200ms cubic-bezier(0.2, 0, 0, 1);
}

.right-panel.dragging,
.right-panel.dragging .right-panel-inner {
  transition: none;
}

.right-shell.expanded {
  flex: 1;
  min-width: 0;
}

.right-shell.expanded .right-panel {
  flex: 1;
  width: 100% !important;
}

.right-shell.collapsed .right-panel {
  opacity: 0;
  pointer-events: none;
}

.right-shell.collapsed .right-panel-inner {
  transform: translateX(12px);
}

.right-header {
  height: 40px;
  flex-shrink: 0;
  padding: 0 10px 0 12px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  border-bottom: 1px solid var(--border-subtle);
}

.ws-selector {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 6px;
}

.header-icon {
  color: var(--accent);
  flex-shrink: 0;
}

.ws-select {
  flex: 1;
  min-width: 0;
  background: transparent;
  border: none;
  outline: none;
  font-size: 12.5px;
  font-weight: 600;
  color: var(--text-primary);
  cursor: pointer;
}

.ws-empty-label {
  font-size: 12.5px;
  font-weight: 600;
  color: var(--text-secondary);
}

.header-actions {
  display: flex;
  align-items: center;
  gap: 2px;
}

.hdr-btn {
  width: 26px;
  height: 26px;
  border-radius: 6px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.hdr-btn:hover:not(:disabled) {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.hdr-btn:disabled {
  opacity: 0.4;
  cursor: default;
}

.spin {
  animation: spin 0.9s linear infinite;
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

.breadcrumb-bar {
  padding: 4px 12px;
  font-size: 11px;
  color: var(--text-muted);
  border-bottom: 1px solid var(--border-subtle);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.crumb-sep {
  margin: 0 4px;
  opacity: 0.6;
}

.tab-bar {
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 5px 8px;
  border-bottom: 1px solid var(--border-subtle);
  overflow-x: auto;
  flex-shrink: 0;
}

.panel-tab {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 8px;
  border-radius: 7px;
  font-size: 12px;
  color: var(--text-secondary);
  cursor: pointer;
  flex-shrink: 0;
  max-width: 170px;
}

.panel-tab:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.panel-tab.active {
  background: var(--bg-surface);
  color: var(--text-primary);
  font-weight: 500;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.06);
}

.panel-tab.conflict {
  border: 1px solid var(--danger);
}

.tab-title {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tab-dirty-dot {
  color: var(--accent);
  font-size: 9px;
  line-height: 1;
}

.tab-diag-badge {
  padding: 0 4px;
  border-radius: 4px;
  font-size: 10px;
  font-weight: 600;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.tab-diag-badge.has-err {
  background: var(--danger-soft);
  color: var(--danger);
}

.tab-close {
  width: 16px;
  height: 16px;
  border-radius: 4px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
}

.tab-close:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.dirty-close-bar,
.conflict-bar,
.user-edits-warning-banner {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 8px 10px;
  font-size: 11.5px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--danger-soft);
  color: var(--danger);
  flex-shrink: 0;
}

.user-edits-warning-banner {
  flex-direction: row;
  align-items: center;
  font-weight: 600;
}

.conflict-msg {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
}

.bar-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.bar-btn {
  padding: 3px 8px;
  border-radius: 6px;
  font-size: 11px;
  background: var(--bg-surface);
  color: var(--text-primary);
  border: 1px solid var(--border-strong);
}

.bar-btn.primary {
  background: var(--accent);
  color: var(--text-on-accent);
  border-color: transparent;
}

.bar-btn.danger {
  background: var(--danger);
  color: #ffffff;
  border-color: transparent;
}

.right-body {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.empty-ws {
  flex: 1;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 10px;
  padding: 24px;
  text-align: center;
  color: var(--text-muted);
  font-size: 12.5px;
}

.empty-icon {
  color: var(--accent);
  opacity: 0.75;
}

.open-ws-btn {
  padding: 7px 14px;
  border-radius: 9px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 12.5px;
  font-weight: 500;
}

.open-ws-btn:hover {
  background: var(--accent-hover);
}

.tree-scroll {
  flex: 1;
  overflow-y: auto;
  padding: 6px;
}

.preview-skeleton {
  padding: 22px 18px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.skel-line {
  height: 11px;
  border-radius: 6px;
  background: var(--bg-surface-hover);
}

@media (prefers-reduced-motion: no-preference) {
  .skel-line {
    background: linear-gradient(
      90deg,
      var(--bg-surface-hover) 0%,
      var(--bg-surface-active) 50%,
      var(--bg-surface-hover) 100%
    );
    background-size: 200% 100%;
    animation: skelSweep 1.5s ease-in-out infinite;
  }
}

@keyframes skelSweep {
  from {
    background-position: 100% 0;
  }
  to {
    background-position: -100% 0;
  }
}

.skel-line.w-45 { width: 45%; }
.skel-line.w-60 { width: 60%; }
.skel-line.w-70 { width: 70%; }
.skel-line.w-85 { width: 85%; }
.skel-line.w-90 { width: 90%; }

.skel-caption {
  margin-top: 4px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.preview-state {
  padding: 24px;
  text-align: center;
  font-size: 12.5px;
  color: var(--text-muted);
}

.preview-state.err {
  color: var(--danger);
}

.md-toolbar {
  display: flex;
  gap: 4px;
  padding: 6px 10px;
  border-bottom: 1px solid var(--border-subtle);
  flex-shrink: 0;
}

.md-mode-btn {
  padding: 3px 9px;
  border-radius: 6px;
  font-size: 11.5px;
  color: var(--text-secondary);
}

.md-mode-btn.active {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.md-preview {
  flex: 1;
  overflow-y: auto;
  padding: 14px;
}

.editor-status-bar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 5px 10px;
  background: var(--bg-code-header);
  border-bottom: 1px solid var(--border-subtle);
  flex-shrink: 0;
}

.status-left,
.status-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.status-chip {
  font-size: 11px;
  color: var(--text-muted);
  padding: 1px 6px;
  border-radius: 4px;
  background: var(--bg-surface);
}

.status-chip.mono {
  font-family: 'Cascadia Code', Consolas, monospace;
}

.status-chip.diag {
  color: var(--danger);
  background: var(--danger-soft);
}

.status-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 8px;
  border-radius: 6px;
  font-size: 11px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  color: var(--text-primary);
}

.status-btn.primary {
  background: var(--accent);
  color: var(--text-on-accent);
  border-color: transparent;
}

.status-btn:disabled {
  opacity: 0.45;
  cursor: default;
}

.monaco-host-wrap {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}
</style>
