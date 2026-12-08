<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import {
  Bot,
  CheckCircle2,
  ChevronRight,
  Code2,
  FileCode2,
  FilePlus2,
  FileSearch,
  FileSpreadsheet,
  FileText,
  FolderOpen,
  GitCompare,
  Globe,
  Loader2,
  RotateCcw,
  Search,
  Terminal,
  Wrench,
  XCircle,
} from 'lucide-vue-next'
import type { ToolTrace } from '@/bridge/types'
import { useChatStore } from '@/stores/chat'
import { useWorkspaceStore } from '@/stores/workspace'
import {
  computeDiffStats,
  describeToolCall,
  extractCommandTailPreview,
  formatElapsed,
  formatToolDuration,
  isSoftExplorationMiss,
  resolveWorkspaceToolPath,
} from '@/utils/toolCardFormat'

const props = defineProps<{
  trace: ToolTrace
  compact?: boolean
}>()

const chatStore = useChatStore()
const workspaceStore = useWorkspaceStore()

const softMiss = computed(() => isSoftExplorationMiss(props.trace))

// Auto-expand hard/denied tool failures, while keeping soft exploratory path-miss probes compact
const expanded = ref(
  (props.trace.status === 'error' || props.trace.status === 'denied') && !softMiss.value,
)
const userToggled = ref(false)
const undoing = ref(false)

watch(
  () => props.trace.status,
  (status) => {
    if (!userToggled.value && (status === 'error' || status === 'denied') && !isSoftExplorationMiss(props.trace)) {
      expanded.value = true
    }
  },
)

function toggleExpanded(): void {
  userToggled.value = true
  expanded.value = !expanded.value
}

const descriptor = computed(() => describeToolCall(props.trace.toolName, props.trace.arguments))
const diffStats = computed(() => computeDiffStats(props.trace.diff))
const durationLabel = computed(() => formatToolDuration(props.trace.durationMs))

const resolvedWorkspaceFile = computed(() => {
  const raw = descriptor.value.filePath
  if (!raw) return null
  return resolveWorkspaceToolPath(raw, workspaceStore.activeWorkspace?.path)
})

const canOpenInEditor = computed(
  () =>
    props.trace.status !== 'denied' &&
    Boolean(workspaceStore.activeWorkspace?.path) &&
    Boolean(resolvedWorkspaceFile.value?.withinWorkspace),
)

const liveTailPreview = computed(() => {
  if (expanded.value) return ''
  if (props.trace.status !== 'running' || descriptor.value.category !== 'command') return ''
  return extractCommandTailPreview(props.trace.output, 3)
})

// Live elapsed timer, only ticking while this card is running and has a client start time.
const nowMs = ref(Date.now())
let tickTimer: ReturnType<typeof setInterval> | null = null

function stopTicking(): void {
  if (tickTimer !== null) {
    clearInterval(tickTimer)
    tickTimer = null
  }
}

watch(
  () => props.trace.status === 'running' && typeof props.trace.startedAt === 'number',
  (shouldTick) => {
    stopTicking()
    if (shouldTick) {
      nowMs.value = Date.now()
      tickTimer = setInterval(() => {
        nowMs.value = Date.now()
      }, 100)
    }
  },
  { immediate: true },
)

onBeforeUnmount(stopTicking)

const elapsedLabel = computed(() =>
  props.trace.status === 'running' && typeof props.trace.startedAt === 'number'
    ? formatElapsed(Math.max(0, nowMs.value - props.trace.startedAt))
    : '',
)

async function openFileInEditor(): Promise<void> {
  const resolved = resolvedWorkspaceFile.value
  if (!resolved || !canOpenInEditor.value) return
  await workspaceStore.openFileTab({
    name: resolved.name,
    path: resolved.fullPath,
    relativePath: resolved.relativePath,
  })
}

async function openDiffInEditor(): Promise<void> {
  const resolved = resolvedWorkspaceFile.value
  if (!resolved || !canOpenInEditor.value) return
  await workspaceStore.openDiffPreviewTab(resolved.fullPath, props.trace.snapshotId ?? null)
}

async function handleUndo(): Promise<void> {
  if (!props.trace.snapshotId || props.trace.undone || undoing.value) return
  undoing.value = true
  try {
    await chatStore.undoSnapshot(props.trace)
  } finally {
    undoing.value = false
  }
}
</script>

<template>
  <div
    class="tool-card"
    :class="[
      {
        compact,
        'is-running': trace.status === 'running',
        'is-soft-miss': softMiss,
        'is-error': (trace.status === 'error' && !softMiss) || trace.status === 'denied',
      },
      `cat-${descriptor.category}`,
    ]"
  >
    <div
      role="button"
      tabindex="0"
      :aria-expanded="expanded"
      class="tool-header"
      @click="toggleExpanded"
      @keydown.enter.self.prevent="toggleExpanded"
      @keydown.space.self.prevent="toggleExpanded"
    >
      <ChevronRight :size="13" class="chevron" :class="{ open: expanded }" />

      <span class="tool-icon" :title="trace.toolName">
        <FileText v-if="descriptor.icon === 'file-read'" :size="13" />
        <FilePlus2 v-else-if="descriptor.icon === 'file-add'" :size="13" />
        <FileCode2 v-else-if="descriptor.icon === 'file-edit'" :size="13" />
        <FolderOpen v-else-if="descriptor.icon === 'folder'" :size="13" />
        <Search v-else-if="descriptor.icon === 'search'" :size="13" />
        <FileSearch v-else-if="descriptor.icon === 'code-search'" :size="13" />
        <Code2 v-else-if="descriptor.icon === 'code-symbol'" :size="13" />
        <Globe v-else-if="descriptor.icon === 'globe'" :size="13" />
        <FileSpreadsheet v-else-if="descriptor.icon === 'office'" :size="13" />
        <Bot v-else-if="descriptor.icon === 'agent'" :size="13" />
        <Terminal v-else-if="descriptor.icon === 'terminal'" :size="13" />
        <Wrench v-else :size="13" />
      </span>

      <span class="tool-verb" :title="trace.toolName">{{ descriptor.verb }}</span>

      <button
        v-if="descriptor.filePath && descriptor.fileName && canOpenInEditor"
        type="button"
        class="file-chip"
        :title="`在右侧编辑器打开 ${descriptor.filePath}`"
        @click.stop="openFileInEditor"
      >
        {{ descriptor.fileName }}
      </button>
      <span
        v-else-if="descriptor.filePath && descriptor.fileName"
        class="file-chip static"
        :title="descriptor.filePath"
      >
        {{ descriptor.fileName }}
      </span>
      <span v-else-if="descriptor.summary" class="tool-summary" :title="descriptor.summary">
        {{ descriptor.summary }}
      </span>

      <span v-if="diffStats" class="diff-stats" title="代码行变更统计">
        <em v-if="diffStats.added > 0" class="diff-add">+{{ diffStats.added }}</em>
        <em v-if="diffStats.removed > 0" class="diff-del">-{{ diffStats.removed }}</em>
      </span>

      <span
        class="status-badge"
        :class="softMiss ? 'soft-miss' : trace.status === 'completed' ? 'success' : trace.status"
      >
        <Loader2 v-if="trace.status === 'running'" :size="11" class="spin" />
        <CheckCircle2 v-else-if="trace.status === 'success' || trace.status === 'completed'" :size="11" />
        <XCircle v-else :size="11" />
        <span>{{
          trace.status === 'running'
            ? '执行中'
            : trace.status === 'success' || trace.status === 'completed'
              ? '完成'
              : trace.status === 'denied'
                ? '已拒绝'
                : softMiss
                  ? '路径未命中'
                  : '失败'
        }}</span>
      </span>

      <button
        v-if="canOpenInEditor && (trace.snapshotId || trace.diff) && (trace.status === 'success' || trace.status === 'completed')"
        type="button"
        class="action-pill"
        title="在编辑器对照查看 Diff"
        @click.stop="openDiffInEditor"
      >
        <GitCompare :size="11" />
        <span>Diff</span>
      </button>

      <button
        v-if="trace.snapshotId && (trace.status === 'success' || trace.status === 'completed')"
        type="button"
        class="undo-btn"
        :class="{ undone: trace.undone }"
        :disabled="trace.undone || undoing"
        title="还原修改前原文件"
        @click.stop="handleUndo"
      >
        <RotateCcw :size="11" />
        <span>{{ trace.undone ? '已撤销' : undoing ? '还原中…' : '撤销' }}</span>
      </button>

      <span v-if="elapsedLabel" class="duration live">{{ elapsedLabel }}</span>
      <span v-else-if="durationLabel" class="duration">{{ durationLabel }}</span>
    </div>

    <div v-if="liveTailPreview" class="live-tail-preview" @click="toggleExpanded">
      <pre>{{ liveTailPreview }}</pre>
    </div>

    <div class="accordion-wrap" :class="{ open: expanded }">
      <div class="accordion-inner">
        <div class="tool-body selectable-text">
          <div class="tool-raw-meta">
            <span class="raw-tool-id">{{ trace.toolName }}</span>
            <span v-if="descriptor.filePath" class="raw-tool-path">{{ descriptor.filePath }}</span>
          </div>
          <div v-if="trace.arguments" class="tool-section">
            <div class="section-title">参数</div>
            <pre class="section-pre">{{ trace.arguments }}</pre>
          </div>
          <div v-if="trace.diff" class="tool-section">
            <div class="section-title">Unified Diff</div>
            <pre class="section-pre diff-pre">{{ trace.diff }}</pre>
          </div>
          <div v-if="trace.output" class="tool-section">
            <div class="section-title">输出</div>
            <pre class="section-pre">{{ trace.output }}</pre>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.tool-card {
  margin: 6px 0;
  border-radius: 10px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  overflow: hidden;
  transition: border-color 0.18s ease, box-shadow 0.18s ease;
}

@media (prefers-reduced-motion: no-preference) {
  .tool-card {
    animation: toolCardEnter 200ms var(--ease-out-expo, ease-out) both;
  }
}

.tool-card.compact {
  margin: 2px 0;
  border-color: transparent;
  background: transparent;
  border-radius: 8px;
}

.tool-card.is-running:not(.compact) {
  border-color: var(--accent-ring);
}

.tool-card.is-error {
  border-color: var(--danger);
}

@keyframes toolCardEnter {
  from {
    opacity: 0;
    transform: translateY(4px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.tool-header {
  width: 100%;
  padding: 6px 10px;
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12.5px;
  text-align: left;
  cursor: pointer;
  user-select: none;
  transition: background 0.14s ease;
}

.tool-card.compact .tool-header {
  padding: 4px 8px;
  border-radius: 7px;
}

.tool-header:hover {
  background: var(--bg-surface-hover);
}

.tool-header:focus-visible {
  outline: 2px solid var(--accent);
  outline-offset: -2px;
}

.chevron {
  color: var(--text-muted);
  flex-shrink: 0;
  transition: transform 180ms var(--ease-out-expo, ease-out);
}

.chevron.open {
  transform: rotate(90deg);
}

.tool-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  flex-shrink: 0;
}

.cat-edit .tool-icon,
.cat-office .tool-icon {
  color: var(--accent);
}

.tool-verb {
  font-weight: 600;
  color: var(--text-primary);
  flex-shrink: 0;
}

.tool-card.compact .tool-verb {
  font-weight: 500;
  color: var(--text-secondary);
}

.file-chip {
  display: inline-flex;
  align-items: center;
  min-width: 0;
  max-width: 240px;
  padding: 1px 7px;
  border-radius: 5px;
  background: var(--bg-inline-code);
  border: 1px solid var(--border-inline-code);
  color: var(--text-inline-code);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  transition: background 0.14s ease, border-color 0.14s ease;
}

.file-chip:not(.static):hover {
  border-color: var(--accent);
  background: var(--accent-soft);
}

.file-chip.static {
  cursor: default;
}

.tool-summary {
  min-width: 0;
  flex: 0 1 auto;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  color: var(--text-muted);
}

.diff-stats {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11px;
  font-weight: 600;
  flex-shrink: 0;
}

.diff-stats em {
  font-style: normal;
}

.diff-add {
  color: var(--hljs-addition-text, var(--accent));
}

.diff-del {
  color: var(--hljs-deletion-text, var(--danger));
}

.status-badge {
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 1.5px 7px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 500;
}

.status-badge.running {
  background: var(--accent-soft);
  color: var(--accent);
}

@media (prefers-reduced-motion: no-preference) {
  .status-badge.running {
    box-shadow: 0 0 0 0 var(--accent-ring);
    animation: runningRing 1.6s ease-out infinite;
  }
}

@keyframes runningRing {
  0% {
    box-shadow: 0 0 0 0 var(--accent-ring);
  }
  70% {
    box-shadow: 0 0 0 5px transparent;
  }
  100% {
    box-shadow: 0 0 0 0 transparent;
  }
}

.status-badge.success {
  background: var(--accent-soft);
  color: var(--accent);
}

.tool-card.compact .status-badge.success {
  background: transparent;
  padding: 0 2px;
}

.status-badge.error,
.status-badge.denied {
  background: var(--danger-soft);
  color: var(--danger);
}

.status-badge.soft-miss {
  background: var(--bg-surface-hover);
  color: var(--text-muted);
}

.tool-card.is-soft-miss {
  border-color: var(--border-subtle);
}

.spin {
  animation: spin 1s linear infinite;
}

@media (prefers-reduced-motion: reduce) {
  .spin {
    animation-duration: 5s;
  }
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

.action-pill,
.undo-btn {
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 500;
  background: var(--bg-surface-hover);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease, border-color 0.14s ease;
}

.action-pill:hover,
.undo-btn:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent);
  background: var(--accent-soft);
}

.undo-btn.undone,
.undo-btn:disabled {
  opacity: 0.65;
  cursor: default;
}

.duration {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
}

.duration.live {
  color: var(--accent);
}

.live-tail-preview {
  padding: 5px 10px 7px 30px;
  border-top: 1px dashed var(--border-subtle);
  background: var(--bg-code);
  cursor: pointer;
}

.live-tail-preview pre {
  margin: 0;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11px;
  line-height: 1.45;
  color: var(--text-secondary);
  white-space: pre-wrap;
  word-break: break-all;
}

.accordion-wrap {
  display: grid;
  grid-template-rows: 0fr;
  visibility: hidden;
  transition:
    grid-template-rows 220ms var(--ease-out-expo),
    visibility 0s linear 220ms;
}

.accordion-wrap.open {
  grid-template-rows: 1fr;
  visibility: visible;
  transition:
    grid-template-rows 220ms var(--ease-out-expo),
    visibility 0s linear 0s;
}

.accordion-inner {
  min-height: 0;
  overflow: hidden;
}

.tool-body {
  padding: 8px 10px 10px;
  border-top: 1px solid var(--border-subtle);
  background: var(--bg-code);
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.tool-raw-meta {
  display: flex;
  align-items: center;
  gap: 8px;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11px;
  color: var(--text-muted);
}

.raw-tool-id {
  padding: 1px 6px;
  border-radius: 4px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.raw-tool-path {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.section-title {
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
  margin-bottom: 3px;
}

.section-pre {
  margin: 0;
  padding: 8px;
  border-radius: 7px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  line-height: 1.45;
  max-height: 220px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
}
</style>
