<script setup lang="ts">
import { computed, markRaw, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import {
  CheckCircle2,
  Folder,
  Loader2,
  Terminal as TerminalIcon,
  Trash2,
  XCircle,
} from 'lucide-vue-next'
import type { IDisposable, ITheme, Terminal as XTermTerminal } from '@xterm/xterm'
import type { FitAddon } from '@xterm/addon-fit'
import { rpc } from '@/bridge/rpc'
import type {
  TerminalExitEvent,
  TerminalOutputEvent,
  TerminalSessionDto,
  ThemeId,
} from '@/bridge/types'
import {
  cssColorToHex,
  getThemeTokensDocument,
  isThemeId,
  observeThemeChanges,
} from '@/utils/monacoThemeBridge'
import {
  MAX_COMMAND_HISTORY_BYTES,
  MAX_COMMAND_HISTORY_ENTRIES,
  Osc633CommandTracker,
  type TerminalCommandEntry,
  type TerminalPhase,
} from '@/utils/osc633Parser'

const props = withDefaults(
  defineProps<{
    backendAvailable?: boolean
    autoConnect?: boolean
    cwd?: string
    shell?: string
    expectedNonce?: string
    themeId?: ThemeId
    initialOutput?: string
  }>(),
  {
    backendAvailable: false,
    autoConnect: true,
  },
)

const emit = defineEmits<{
  (e: 'input', data: string): void
  (e: 'resize', size: { cols: number; rows: number }): void
}>()

const terminalHostRef = ref<HTMLElement | null>(null)
const terminal = shallowRef<XTermTerminal | null>(null)
const fitAddon = shallowRef<FitAddon | null>(null)
const mountError = ref<string | null>(null)
const terminalReady = ref(false)
const activeSessionId = ref<string | null>(null)
const backendConnected = ref(false)
const isInteractive = computed(() => backendConnected.value || props.backendAvailable)

const tracker = new Osc633CommandTracker({
  expectedNonce: props.expectedNonce,
  maxEntries: MAX_COMMAND_HISTORY_ENTRIES,
  maxTotalBytes: MAX_COMMAND_HISTORY_BYTES,
})

const phase = ref<TerminalPhase>('idle')
const cwd = ref('')
const lastExitCode = ref<number | null>(null)
const commands = ref<TerminalCommandEntry[]>([])
const totalBytes = ref(0)
const rejectedCount = ref(0)
const evictedCount = ref(0)
const selectedCommandId = ref<number | null>(null)

const pendingTerminalWrites: string[] = []
let pendingWriteBytes = 0
let resizeObserver: ResizeObserver | null = null
let stopThemeObserver: (() => void) | null = null
let stopOutputListener: (() => void) | null = null
let stopExitListener: (() => void) | null = null
let dataDisposable: IDisposable | null = null
let resizeDisposable: IDisposable | null = null
let isDisposed = false

function resolveActiveThemeId(): ThemeId {
  if (props.themeId && isThemeId(props.themeId)) {
    return props.themeId
  }
  if (typeof document !== 'undefined') {
    const attr = document.documentElement.getAttribute('data-theme')
    if (attr && isThemeId(attr)) {
      return attr
    }
  }
  return 'warm-jade'
}

function buildXtermTheme(themeId: ThemeId): ITheme {
  const doc = getThemeTokensDocument()
  const entry = doc.themes[themeId] ?? doc.themes['warm-jade']
  const isDark = entry.colorScheme === 'dark'

  let computedStyles: CSSStyleDeclaration | null = null
  if (typeof document !== 'undefined' && typeof getComputedStyle === 'function') {
    const root = document.documentElement
    const attr = root.getAttribute('data-theme')
    if (!attr || attr === themeId) {
      computedStyles = getComputedStyle(root)
    }
  }

  const readHex = (tokenName: string, fallback: string): string => {
    const runtimeRaw = computedStyles?.getPropertyValue(tokenName)?.trim()
    if (runtimeRaw) {
      const parsed = cssColorToHex(runtimeRaw)
      if (parsed) return parsed
    }
    const tokenRaw = entry.tokens[tokenName]
    if (tokenRaw) {
      const parsed = cssColorToHex(tokenRaw)
      if (parsed) return parsed
    }
    return fallback
  }

  const background = readHex('--bg-code', isDark ? '#0b0f14' : '#f5f7f6')
  const foreground = readHex('--text-primary', isDark ? '#e6edf3' : '#17211c')
  const accent = readHex('--accent', isDark ? '#2dd4bf' : '#10b981')

  return {
    background,
    foreground,
    cursor: accent,
    cursorAccent: background,
    selectionBackground: readHex('--accent-ring', isDark ? '#2dd4bf52' : '#10b98147'),
    selectionInactiveBackground: readHex('--accent-soft', isDark ? '#2dd4bf24' : '#10b9811f'),
    scrollbarSliderBackground: readHex('--border-subtle', isDark ? '#e6edf314' : '#17211c14'),
    scrollbarSliderHoverBackground: readHex('--border-strong', isDark ? '#e6edf329' : '#17211c24'),
    scrollbarSliderActiveBackground: readHex('--text-muted', isDark ? '#657386' : '#84968d'),
    overviewRulerBorder: readHex('--border-subtle', isDark ? '#e6edf314' : '#17211c14'),
    black: isDark ? '#161d27' : '#17211c',
    red: readHex('--danger', isDark ? '#f87171' : '#e5484d'),
    green: readHex('--hljs-keyword', accent),
    yellow: readHex('--hljs-number', isDark ? '#fbbf24' : '#b45309'),
    blue: readHex('--hljs-function', isDark ? '#7dd3fc' : '#0369a1'),
    magenta: readHex('--hljs-type', isDark ? '#c4b5fd' : '#7c3aed'),
    cyan: readHex('--hljs-string', isDark ? '#5eead4' : '#0f766e'),
    white: isDark ? '#e6edf3' : '#52635b',
    brightBlack: readHex('--text-muted', isDark ? '#657386' : '#84968d'),
    brightRed: readHex('--hljs-deletion-text', isDark ? '#fca5a5' : '#b91c1c'),
    brightGreen: readHex('--hljs-addition-text', isDark ? '#5eead4' : '#047857'),
    brightYellow: readHex('--hljs-number', isDark ? '#fcd34d' : '#d97706'),
    brightBlue: readHex('--hljs-function', isDark ? '#93c5fd' : '#0284c7'),
    brightMagenta: readHex('--hljs-variable', isDark ? '#f472b6' : '#be185d'),
    brightCyan: accent,
    brightWhite: isDark ? '#ffffff' : '#141c29',
  }
}

function applyXtermTheme(themeId: ThemeId): void {
  if (!terminal.value) return
  terminal.value.options.theme = buildXtermTheme(themeId)
}

function syncTrackerState(): void {
  const snap = tracker.getSnapshot()
  phase.value = snap.phase
  cwd.value = snap.cwd
  lastExitCode.value = snap.lastExitCode
  commands.value = [...snap.commands]
  totalBytes.value = snap.totalBytes
  rejectedCount.value = snap.rejectedCount
  evictedCount.value = snap.evictedCount
}

function fitTerminal(): void {
  const host = terminalHostRef.value
  const fit = fitAddon.value
  if (!host || !fit || isDisposed) return
  if (host.clientWidth <= 0 || host.clientHeight <= 0) return
  try {
    fit.fit()
  } catch {
    // Ignore transient layout measurements during panel collapse
  }
}

function enqueuePendingWrite(chunk: string): void {
  if (!chunk) return
  pendingTerminalWrites.push(chunk)
  pendingWriteBytes += chunk.length
  while (pendingTerminalWrites.length > 1 && pendingWriteBytes > MAX_COMMAND_HISTORY_BYTES) {
    const removed = pendingTerminalWrites.shift()
    if (removed) {
      pendingWriteBytes = Math.max(0, pendingWriteBytes - removed.length)
    }
  }
}

function writeChunk(chunk: string): void {
  if (!chunk) return
  tracker.feed(chunk)
  syncTrackerState()

  if (terminal.value) {
    terminal.value.write(chunk)
  } else {
    enqueuePendingWrite(chunk)
  }
}

function clear(): void {
  tracker.clear()
  pendingTerminalWrites.length = 0
  pendingWriteBytes = 0
  selectedCommandId.value = null
  syncTrackerState()
  terminal.value?.clear()
}

function setExpectedNonce(nonce: string | undefined): void {
  tracker.setExpectedNonce(nonce)
}

function getSnapshot() {
  const snap = tracker.getSnapshot()
  return {
    phase: snap.phase,
    cwd: snap.cwd,
    lastExitCode: snap.lastExitCode,
    commandsCount: snap.commands.length,
    totalBytes: snap.totalBytes,
    rejectedCount: snap.rejectedCount,
    evictedCount: snap.evictedCount,
  }
}

const phaseLabel = computed(() => {
  switch (phase.value) {
    case 'running':
      return '运行中'
    case 'prompt':
      return '等待输入'
    case 'input':
      return '键入命令'
    default:
      return '空闲'
  }
})

const recentCommands = computed(() => {
  if (commands.value.length <= 24) {
    return commands.value
  }
  return commands.value.slice(-24)
})

const selectedCommand = computed(() => {
  if (selectedCommandId.value === null) return null
  return commands.value.find((cmd) => cmd.id === selectedCommandId.value) ?? null
})

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`
}

watch(
  () => props.expectedNonce,
  (nextNonce) => {
    tracker.setExpectedNonce(nextNonce)
  },
)

watch(
  () => props.themeId,
  (nextTheme) => {
    if (nextTheme && isThemeId(nextTheme)) {
      applyXtermTheme(nextTheme)
    }
  },
)

watch(
  () => isInteractive.value,
  (available) => {
    if (terminal.value) {
      terminal.value.options.disableStdin = !available
      terminal.value.options.cursorBlink = available
    }
  },
)

onMounted(async () => {
  if (props.initialOutput) {
    writeChunk(props.initialOutput)
  }

  try {
    const [{ Terminal }, { FitAddon }] = await Promise.all([
      import('@xterm/xterm'),
      import('@xterm/addon-fit'),
      import('@xterm/xterm/css/xterm.css'),
    ])

    if (isDisposed || !terminalHostRef.value) {
      return
    }

    const activeTheme = resolveActiveThemeId()
    const termInstance = markRaw(
      new Terminal({
        allowProposedApi: false,
        convertEol: true,
        cursorBlink: isInteractive.value,
        cursorStyle: 'bar',
        disableStdin: !isInteractive.value,
        fontFamily: "'Cascadia Code', 'JetBrains Mono', 'Consolas', monospace",
        fontSize: 12.5,
        lineHeight: 1.38,
        scrollback: 5000,
        theme: buildXtermTheme(activeTheme),
      }),
    )
    const fitInstance = markRaw(new FitAddon())

    termInstance.loadAddon(fitInstance)
    termInstance.open(terminalHostRef.value)

    terminal.value = termInstance
    fitAddon.value = fitInstance
    terminalReady.value = true

    dataDisposable = termInstance.onData((data) => {
      if (!isInteractive.value) return
      if (activeSessionId.value) {
        void rpc.call('terminal.write', { sessionId: activeSessionId.value, data }).catch(() => {})
      }
      emit('input', data)
    })

    resizeDisposable = termInstance.onResize((size) => {
      if (!isInteractive.value) return
      if (activeSessionId.value) {
        void rpc
          .call('terminal.resize', { sessionId: activeSessionId.value, cols: size.cols, rows: size.rows })
          .catch(() => {})
      }
      emit('resize', size)
    })

    if (pendingTerminalWrites.length > 0) {
      for (const chunk of pendingTerminalWrites) {
        termInstance.write(chunk)
      }
      pendingTerminalWrites.length = 0
      pendingWriteBytes = 0
    }

    fitTerminal()

    if (typeof ResizeObserver !== 'undefined' && terminalHostRef.value) {
      resizeObserver = new ResizeObserver(() => {
        fitTerminal()
      })
      resizeObserver.observe(terminalHostRef.value)
    }

    stopThemeObserver = observeThemeChanges((nextTheme) => {
      if (!props.themeId) {
        applyXtermTheme(nextTheme)
      }
    })

    if (props.autoConnect && rpc.isWebView) {
      stopOutputListener = rpc.on<TerminalOutputEvent>('terminal.output', (evt) => {
        if (evt && evt.sessionId === activeSessionId.value && evt.data) {
          writeChunk(evt.data)
        }
      })

      stopExitListener = rpc.on<TerminalExitEvent>('terminal.exit', (evt) => {
        if (evt && evt.sessionId === activeSessionId.value) {
          backendConnected.value = false
          lastExitCode.value = evt.exitCode
        }
      })

      const session = await rpc.call<TerminalSessionDto>('terminal.create', {
        cwd: props.cwd,
        shell: props.shell,
        cols: termInstance.cols || 120,
        rows: termInstance.rows || 30,
      })

      if (isDisposed) {
        void rpc.call('terminal.close', { sessionId: session.sessionId }).catch(() => {})
        return
      }

      activeSessionId.value = session.sessionId
      backendConnected.value = session.isRunning
      if (session.osc633Nonce) {
        tracker.setExpectedNonce(session.osc633Nonce)
      }
      if (session.cwd && !cwd.value) {
        cwd.value = session.cwd
      }
      termInstance.options.disableStdin = !isInteractive.value
      termInstance.options.cursorBlink = isInteractive.value
    }
  } catch (err) {
    mountError.value = err instanceof Error ? err.message : String(err)
  }
})

onBeforeUnmount(() => {
  isDisposed = true
  stopOutputListener?.()
  stopOutputListener = null
  stopExitListener?.()
  stopExitListener = null
  if (activeSessionId.value) {
    const sid = activeSessionId.value
    activeSessionId.value = null
    backendConnected.value = false
    void rpc.call('terminal.close', { sessionId: sid }).catch(() => {})
  }
  resizeObserver?.disconnect()
  resizeObserver = null
  stopThemeObserver?.()
  stopThemeObserver = null
  dataDisposable?.dispose()
  dataDisposable = null
  resizeDisposable?.dispose()
  resizeDisposable = null
  fitAddon.value?.dispose()
  fitAddon.value = null
  terminal.value?.dispose()
  terminal.value = null
})

defineExpose({
  writeChunk,
  clear,
  fit: fitTerminal,
  setExpectedNonce,
  getSnapshot,
})
</script>

<template>
  <section class="terminal-panel" aria-label="集成终端面板">
    <!-- Top OSC 633 Status Header -->
    <header class="terminal-header">
      <div class="terminal-status-group">
        <span class="terminal-title">
          <TerminalIcon :size="14" />
          <span>终端</span>
        </span>

        <span
          class="status-pill"
          :class="{
            running: phase === 'running',
            active: phase === 'prompt' || phase === 'input',
          }"
        >
          <Loader2 v-if="phase === 'running'" :size="11" class="spin" />
          <span v-else class="status-dot" />
          <span>{{ phaseLabel }}</span>
        </span>

        <span v-if="cwd" class="cwd-pill" :title="cwd">
          <Folder :size="11" />
          <span class="cwd-text">{{ cwd }}</span>
        </span>

        <span
          v-if="lastExitCode !== null"
          class="exit-pill"
          :class="lastExitCode === 0 ? 'ok' : 'fail'"
        >
          <CheckCircle2 v-if="lastExitCode === 0" :size="11" />
          <XCircle v-else :size="11" />
          <span>exit {{ lastExitCode }}</span>
        </span>
      </div>

      <div class="terminal-meta-group">
        <span
          class="buffer-pill"
          :title="`命令上限 ${MAX_COMMAND_HISTORY_ENTRIES} 条 · 缓冲上限 16 MB · 已淘汰 ${evictedCount} 条 · 已拒收伪造 ${rejectedCount} 条`"
        >
          {{ commands.length }} / {{ MAX_COMMAND_HISTORY_ENTRIES }} · {{ formatBytes(totalBytes) }}
        </span>
        <button
          type="button"
          class="term-icon-btn"
          title="清空终端输出与命令记录"
          @click="clear"
        >
          <Trash2 :size="13" />
        </button>
      </div>
    </header>

    <!-- OSC 633 Command Blocks Strip -->
    <div v-if="recentCommands.length > 0" class="command-blocks-strip">
      <button
        v-for="cmd in recentCommands"
        :key="cmd.id"
        type="button"
        class="command-block-pill"
        :class="{
          selected: selectedCommandId === cmd.id,
          running: cmd.status === 'running',
          failed: cmd.status === 'completed' && cmd.exitCode !== null && cmd.exitCode !== 0,
        }"
        :title="`${cmd.commandLine || '(empty)'}${cmd.cwd ? ` @ ${cmd.cwd}` : ''}`"
        @click="selectedCommandId = selectedCommandId === cmd.id ? null : cmd.id"
      >
        <span class="cmd-name">{{ cmd.commandLine || '(shell)' }}</span>
        <span v-if="cmd.status === 'running'" class="cmd-badge running">…</span>
        <span
          v-else-if="cmd.exitCode !== null"
          class="cmd-badge"
          :class="cmd.exitCode === 0 ? 'ok' : 'fail'"
        >
          {{ cmd.exitCode }}
        </span>
      </button>
    </div>

    <div v-if="selectedCommand" class="command-detail-drawer selectable-text">
      <div class="detail-row">
        <span class="detail-cmd">$ {{ selectedCommand.commandLine || '(empty)' }}</span>
        <span v-if="selectedCommand.cwd" class="detail-cwd">{{ selectedCommand.cwd }}</span>
      </div>
      <pre v-if="selectedCommand.output" class="detail-output">{{ selectedCommand.output }}</pre>
    </div>

    <!-- xterm.js Canvas / DOM Host -->
    <div v-if="mountError" class="terminal-error">
      终端渲染初始化失败：{{ mountError }}
    </div>
    <div ref="terminalHostRef" class="terminal-host selectable-text" />
  </section>
</template>

<style scoped>
.terminal-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 180px;
  background: var(--bg-code);
  border: 1px solid var(--border-subtle);
  border-radius: 10px;
  overflow: hidden;
  color: var(--text-primary);
}

.terminal-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 10px;
  background: var(--bg-code-header);
  border-bottom: 1px solid var(--border-subtle);
  flex-shrink: 0;
}

.terminal-status-group {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  flex: 1;
}

.terminal-title {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-primary);
  flex-shrink: 0;
}

.status-pill,
.cwd-pill,
.exit-pill,
.buffer-pill {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 999px;
  font-size: 11px;
  line-height: 1.4;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-secondary);
}

.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--text-muted);
}

.status-pill.active .status-dot {
  background: var(--accent);
}

.status-pill.running {
  color: var(--accent);
  border-color: var(--accent-ring);
  background: var(--accent-soft);
}

.cwd-pill {
  max-width: 220px;
  min-width: 0;
}

.cwd-text {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.exit-pill.ok {
  color: var(--accent);
  background: var(--accent-soft);
  border-color: var(--accent-ring);
}

.exit-pill.fail {
  color: var(--danger);
  background: var(--danger-soft);
  border-color: var(--danger);
}

.terminal-meta-group {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.buffer-pill {
  font-variant-numeric: tabular-nums;
  color: var(--text-muted);
}

.term-icon-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 24px;
  height: 24px;
  border-radius: 6px;
  color: var(--text-secondary);
}

.term-icon-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.backend-pending-banner {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 7px 10px;
  background: var(--accent-soft);
  border-bottom: 1px solid var(--border-subtle);
  color: var(--text-secondary);
  font-size: 11.5px;
  line-height: 1.45;
  flex-shrink: 0;
}

.banner-icon {
  color: var(--accent);
  margin-top: 2px;
  flex-shrink: 0;
}

.banner-copy {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 8px;
}

.banner-copy strong {
  color: var(--text-primary);
  font-weight: 600;
}

.command-blocks-strip {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 5px 10px;
  overflow-x: auto;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  flex-shrink: 0;
}

.command-block-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 8px;
  border-radius: 6px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-code);
  font-size: 11px;
  color: var(--text-secondary);
  max-width: 180px;
  flex-shrink: 0;
}

.command-block-pill:hover {
  border-color: var(--border-strong);
  color: var(--text-primary);
}

.command-block-pill.selected {
  border-color: var(--accent);
  color: var(--text-primary);
}

.cmd-name {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: 'Cascadia Code', 'JetBrains Mono', monospace;
}

.cmd-badge {
  font-size: 10px;
  font-weight: 600;
  padding: 0 4px;
  border-radius: 4px;
}

.cmd-badge.ok {
  color: var(--accent);
  background: var(--accent-soft);
}

.cmd-badge.fail {
  color: var(--danger);
  background: var(--danger-soft);
}

.cmd-badge.running {
  color: var(--accent);
}

.command-detail-drawer {
  max-height: 120px;
  overflow: auto;
  padding: 6px 10px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  font-size: 11.5px;
  flex-shrink: 0;
}

.detail-row {
  display: flex;
  justify-content: space-between;
  gap: 8px;
  margin-bottom: 4px;
}

.detail-cmd {
  font-family: 'Cascadia Code', 'JetBrains Mono', monospace;
  font-weight: 600;
  color: var(--text-primary);
}

.detail-cwd {
  color: var(--text-muted);
  font-size: 11px;
}

.detail-output {
  margin: 0;
  white-space: pre-wrap;
  word-break: break-word;
  font-family: 'Cascadia Code', 'JetBrains Mono', monospace;
  font-size: 11px;
  color: var(--text-secondary);
}

.terminal-host {
  flex: 1;
  min-height: 0;
  width: 100%;
  padding: 6px 8px;
  overflow: hidden;
}

.terminal-error {
  padding: 12px;
  color: var(--danger);
  font-size: 12px;
}

.spin {
  animation: term-spin 1s linear infinite;
}

@keyframes term-spin {
  from {
    transform: rotate(0deg);
  }
  to {
    transform: rotate(360deg);
  }
}
</style>
