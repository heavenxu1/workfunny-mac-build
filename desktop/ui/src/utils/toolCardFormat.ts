import type { ChatMessage, ToolTrace } from '@/bridge/types'

/** Argument keys checked (in priority order) to build a one-line tool card summary. */
const SUMMARY_KEYS = [
  'path',
  'filePath',
  'file_path',
  'file',
  'relativePath',
  'outputPath',
  'directory',
  'dir',
  'pattern',
  'glob',
  'query',
  'command',
  'url',
  'symbol',
  'name',
  'target',
] as const

const FILE_PATH_KEYS = ['outputPath', 'path', 'filePath', 'file_path', 'file', 'relativePath'] as const

export const TOOL_SUMMARY_MAX_CHARS = 80

export type ToolSemanticCategory = 'explore' | 'edit' | 'command' | 'office' | 'web' | 'agent' | 'other'

export type ToolIconKind =
  | 'file-read'
  | 'file-edit'
  | 'file-add'
  | 'folder'
  | 'search'
  | 'code-search'
  | 'code-symbol'
  | 'terminal'
  | 'globe'
  | 'office'
  | 'agent'
  | 'tool'

export interface ToolCallDescriptor {
  category: ToolSemanticCategory
  icon: ToolIconKind
  verb: string
  summary: string
  filePath: string | null
  fileName: string | null
}

export interface DiffLineStats {
  added: number
  removed: number
}

export interface ExploreActivityGroupItem {
  kind: 'explore_group'
  id: string
  traces: ToolTrace[]
  isRunning: boolean
  runningCount: number
  completedCount: number
  totalDurationMs: number
  earliestStartedAt: number | undefined
  headline: string
  activeDetail: string
}

export interface SingleToolDisplayItem {
  kind: 'single'
  id: string
  trace: ToolTrace
}

export type ToolDisplayItem = ExploreActivityGroupItem | SingleToolDisplayItem

const TOOL_METADATA: Record<
  string,
  { category: ToolSemanticCategory; icon: ToolIconKind; verb: string; bucket?: 'read' | 'search' | 'dir' | 'symbol' | 'web' }
> = {
  read_file: { category: 'explore', icon: 'file-read', verb: '读取文件', bucket: 'read' },
  list_dir: { category: 'explore', icon: 'folder', verb: '浏览目录', bucket: 'dir' },
  find_files: { category: 'explore', icon: 'search', verb: '查找文件', bucket: 'search' },
  rg_search: { category: 'explore', icon: 'code-search', verb: '搜索代码', bucket: 'search' },
  code_outline: { category: 'explore', icon: 'code-symbol', verb: '解析大纲', bucket: 'symbol' },
  find_symbol: { category: 'explore', icon: 'code-symbol', verb: '查找符号', bucket: 'symbol' },
  lsp_symbols: { category: 'explore', icon: 'code-symbol', verb: '符号索引', bucket: 'symbol' },
  lsp_definition: { category: 'explore', icon: 'code-symbol', verb: '定位定义', bucket: 'symbol' },
  lsp_references: { category: 'explore', icon: 'code-symbol', verb: '查找引用', bucket: 'symbol' },
  lsp_hover: { category: 'explore', icon: 'code-symbol', verb: '符号签名', bucket: 'symbol' },
  lsp_diagnostics: { category: 'explore', icon: 'code-symbol', verb: '代码诊断', bucket: 'symbol' },
  lsp_completion: { category: 'explore', icon: 'code-symbol', verb: '语义补全', bucket: 'symbol' },
  tool_search: { category: 'explore', icon: 'search', verb: '检索工具', bucket: 'search' },
  load_skill: { category: 'explore', icon: 'file-read', verb: '加载技能', bucket: 'read' },
  office_read: { category: 'explore', icon: 'office', verb: '读取文档', bucket: 'read' },
  web_search: { category: 'explore', icon: 'globe', verb: '联网搜索', bucket: 'web' },
  web_fetch: { category: 'explore', icon: 'globe', verb: '抓取网页', bucket: 'web' },
  write_file: { category: 'edit', icon: 'file-add', verb: '写入文件' },
  edit_file: { category: 'edit', icon: 'file-edit', verb: '编辑文件' },
  multi_edit_file: { category: 'edit', icon: 'file-edit', verb: '批量修改文件' },
  office_write: { category: 'office', icon: 'office', verb: '生成办公文档' },
  office_update_excel: { category: 'office', icon: 'office', verb: '更新 Excel 表格' },
  office_update_docx: { category: 'office', icon: 'office', verb: '修订 Word 文档' },
  office_update_pptx: { category: 'office', icon: 'office', verb: '更新 PPT 演示稿' },
  run_command: { category: 'command', icon: 'terminal', verb: '执行命令' },
  bg_start: { category: 'command', icon: 'terminal', verb: '启动后台进程' },
  bg_status: { category: 'explore', icon: 'terminal', verb: '查看后台输出', bucket: 'read' },
  bg_stop: { category: 'command', icon: 'terminal', verb: '停止后台进程' },
  spawn_subagent: { category: 'agent', icon: 'agent', verb: '委派子代理' },
}

/** Formats a duration for tool cards: `18 ms`, `4.86 s`, `12.3 s`, `2m 05s`. */
export function formatToolDuration(ms: number | null | undefined): string {
  if (typeof ms !== 'number' || !Number.isFinite(ms) || ms < 0) return ''
  if (ms < 1000) return `${Math.round(ms)} ms`
  if (ms < 10_000) return `${(ms / 1000).toFixed(2)} s`
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`
  const totalSeconds = Math.floor(ms / 1000)
  const minutes = Math.floor(totalSeconds / 60)
  const seconds = totalSeconds % 60
  return `${minutes}m ${String(seconds).padStart(2, '0')}s`
}

/** Formats a live elapsed timer for a running tool: `0.4 s`, `12.7 s`, `2m 05s`. */
export function formatElapsed(ms: number | null | undefined): string {
  if (typeof ms !== 'number' || !Number.isFinite(ms) || ms < 0) return ''
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`
  return formatToolDuration(ms)
}

function collapseWhitespace(value: string): string {
  return value.replace(/\s+/g, ' ').trim()
}

function truncate(value: string, max: number): string {
  if (value.length <= max) return value
  return `${value.slice(0, Math.max(0, max - 1))}…`
}

function parseArgumentsObject(argumentsJson: string | null | undefined): Record<string, unknown> | null {
  if (typeof argumentsJson !== 'string' || !argumentsJson.trim()) return null
  try {
    const parsed = JSON.parse(argumentsJson) as unknown
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return parsed as Record<string, unknown>
    }
  } catch {
    // Ignore malformed JSON
  }
  return null
}

/**
 * Builds a short, human-readable summary of what a tool call targets
 * (e.g. `src/App.vue`, `*.cs`, `dotnet build`). Returns '' when nothing useful is found.
 * Output is plain text and must be rendered via text interpolation (never v-html).
 */
export function summarizeToolArguments(argumentsJson: string | null | undefined): string {
  const record = parseArgumentsObject(argumentsJson)
  if (!record) return ''
  for (const key of SUMMARY_KEYS) {
    const value = record[key]
    if (typeof value === 'string') {
      const cleaned = collapseWhitespace(value)
      if (cleaned) return truncate(cleaned, TOOL_SUMMARY_MAX_CHARS)
    }
  }
  return ''
}

function extractOpenableFilePath(
  toolName: string,
  record: Record<string, unknown> | null,
): { filePath: string; fileName: string } | null {
  if (!record || toolName === 'list_dir' || toolName === 'find_files') return null
  for (const key of FILE_PATH_KEYS) {
    const raw = record[key]
    if (typeof raw !== 'string') continue
    const trimmed = raw.trim()
    if (!trimmed || trimmed.includes('*') || trimmed.includes('?') || /[\\/]$/.test(trimmed)) continue
    const base = trimmed.split(/[\\/]/).pop() || ''
    // Require an extension or explicit file-oriented tool so directories aren't mistaken for files
    const isExplicitFileTool =
      toolName === 'read_file' ||
      toolName === 'write_file' ||
      toolName === 'edit_file' ||
      toolName === 'multi_edit_file' ||
      toolName.startsWith('office_') ||
      toolName.startsWith('lsp_')
    if (!base || (!base.includes('.') && !isExplicitFileTool)) continue
    return { filePath: trimmed, fileName: base }
  }
  return null
}

/**
 * Produces semantic presentation metadata (icon, natural Chinese verb, clickable file path, summary)
 * for any built-in or MCP tool call.
 */
export function describeToolCall(toolName: string, argumentsJson?: string | null): ToolCallDescriptor {
  const normalized = (toolName || '').trim()
  const record = parseArgumentsObject(argumentsJson)
  const summary = summarizeToolArguments(argumentsJson)
  const fileInfo = extractOpenableFilePath(normalized, record)

  const known = TOOL_METADATA[normalized]
  if (known) {
    return {
      category: known.category,
      icon: known.icon,
      verb: known.verb,
      summary,
      filePath: fileInfo?.filePath ?? null,
      fileName: fileInfo?.fileName ?? null,
    }
  }

  if (normalized.startsWith('mcp__')) {
    const parts = normalized.slice(5).split('__').filter(Boolean)
    const label = parts.length >= 2 ? `MCP · ${parts[0]} / ${parts.slice(1).join('.')}` : `MCP · ${normalized.slice(5)}`
    return {
      category: 'other',
      icon: 'tool',
      verb: label,
      summary,
      filePath: fileInfo?.filePath ?? null,
      fileName: fileInfo?.fileName ?? null,
    }
  }

  return {
    category: 'other',
    icon: 'tool',
    verb: normalized || '调用工具',
    summary,
    filePath: fileInfo?.filePath ?? null,
    fileName: fileInfo?.fileName ?? null,
  }
}

/** Resolves a tool's relative or absolute file path against the active workspace root for opening in Monaco. */
export function resolveWorkspaceToolPath(
  rawPath: string,
  workspaceRoot?: string | null,
): { fullPath: string; relativePath: string; name: string; withinWorkspace: boolean } {
  const trimmed = rawPath.trim()
  const isAbs = /^[a-zA-Z]:[\\/]/.test(trimmed) || trimmed.startsWith('\\\\') || trimmed.startsWith('/')
  const name = trimmed.split(/[\\/]/).pop() || trimmed

  if (isAbs) {
    if (workspaceRoot) {
      const normRoot = workspaceRoot.replace(/[\\/]+$/, '')
      const lowerPath = trimmed.toLowerCase()
      const lowerRoot = normRoot.toLowerCase()
      const nextChar = trimmed[normRoot.length]
      if (
        lowerPath.startsWith(lowerRoot) &&
        (nextChar === '\\' || nextChar === '/')
      ) {
        const rest = trimmed.slice(normRoot.length + 1).replace(/^[\\/]+/, '')
        if (rest) {
          return { fullPath: trimmed, relativePath: rest, name, withinWorkspace: true }
        }
      }
    }
    return { fullPath: trimmed, relativePath: name, name, withinWorkspace: false }
  }

  const cleanRel = trimmed.replace(/^(?:\.[\\/])+/, '')
  const escapesParent = cleanRel.split(/[\\/]+/).some((seg) => seg === '..')
  if (!workspaceRoot) {
    return { fullPath: cleanRel, relativePath: cleanRel, name, withinWorkspace: false }
  }
  const sep = workspaceRoot.includes('\\') ? '\\' : '/'
  const normRoot = workspaceRoot.replace(/[\\/]+$/, '')
  const normalizedRel = cleanRel.replace(/[\\/]+/g, sep)
  return {
    fullPath: `${normRoot}${sep}${normalizedRel}`,
    relativePath: cleanRel,
    name,
    withinWorkspace: !escapesParent,
  }
}

/** Counts added (`+`) and removed (`-`) lines in a unified diff string. */
export function computeDiffStats(diff: string | null | undefined): DiffLineStats | null {
  if (typeof diff !== 'string' || !diff.trim()) return null
  let added = 0
  let removed = 0
  const lines = diff.split(/\r?\n/)
  for (const line of lines) {
    if (line.startsWith('+++') || line.startsWith('---') || line.startsWith('@@')) continue
    if (line.startsWith('+')) added += 1
    else if (line.startsWith('-')) removed += 1
  }
  if (added === 0 && removed === 0) return null
  return { added, removed }
}

/** Extracts the last few non-empty lines of command output for a compact live terminal preview. */
export function extractCommandTailPreview(output: string | null | undefined, maxLines = 3): string {
  if (typeof output !== 'string' || !output.trim()) return ''
  const lines = output
    .split(/\r?\n/)
    .map((l) => l.trimEnd())
    .filter((l) => l.trim().length > 0)
  if (lines.length === 0) return ''
  const tail = lines.slice(-maxLines).join('\n')
  return tail.length > 260 ? `…${tail.slice(-259)}` : tail
}

function buildExploreGroupSummary(traces: ToolTrace[]): { headline: string; activeDetail: string } {
  let reads = 0
  let searches = 0
  let dirs = 0
  let symbols = 0
  let webs = 0
  let runningTrace: ToolTrace | null = null

  for (const tr of traces) {
    if (tr.status === 'running') runningTrace = tr
    const meta = TOOL_METADATA[tr.toolName]
    switch (meta?.bucket) {
      case 'read':
        reads += 1
        break
      case 'search':
        searches += 1
        break
      case 'dir':
        dirs += 1
        break
      case 'symbol':
        symbols += 1
        break
      case 'web':
        webs += 1
        break
      default:
        reads += 1
        break
    }
  }

  if (runningTrace) {
    const done = traces.filter((t) => t.status !== 'running').length
    const desc = describeToolCall(runningTrace.toolName, runningTrace.arguments)
    const target = desc.fileName || desc.summary
    return {
      headline: done > 0 ? `正在探索上下文 · 已完成 ${done} 项` : '正在探索上下文',
      activeDetail: target ? `${desc.verb} ${target}` : desc.verb,
    }
  }

  const parts: string[] = []
  if (reads > 0) parts.push(`读取 ${reads} 处`)
  if (searches > 0) parts.push(`搜索 ${searches} 次`)
  if (dirs > 0) parts.push(`浏览 ${dirs} 个目录`)
  if (symbols > 0) parts.push(`语义分析 ${symbols} 次`)
  if (webs > 0) parts.push(`检索网页 ${webs} 次`)

  return {
    headline:
      parts.length > 0
        ? `已探索 ${traces.length} 项上下文（${parts.join(' · ')}）`
        : `已探索 ${traces.length} 项上下文`,
    activeDetail: '',
  }
}

/**
 * True when an exploratory read/search tool missed a candidate path (`FILE_NOT_FOUND` / `TARGET_NOT_FOUND`).
 * Such probes are normal during codebase discovery and should stay compact rather than auto-expanding as hard crashes.
 */
export function isSoftExplorationMiss(
  trace: Pick<ToolTrace, 'toolName' | 'status' | 'output'>,
): boolean {
  if (trace.status !== 'error') return false
  if (TOOL_METADATA[trace.toolName]?.category !== 'explore') return false
  if (typeof trace.output !== 'string' || !trace.output) return false
  return /code:\s*(?:FILE_NOT_FOUND|TARGET_NOT_FOUND)\b/i.test(trace.output)
}

function isGroupableExploreTrace(trace: ToolTrace): boolean {
  if (trace.status === 'error' || trace.status === 'denied') return false
  if (trace.snapshotId || trace.diff) return false
  return TOOL_METADATA[trace.toolName]?.category === 'explore'
}

/**
 * Collapses consecutive read/search/LSP exploration runs (length >= 2, no errors/denials)
 * into a single progressive-disclosure `explore_group` item, while keeping file edits,
 * shell commands, Office writes, single reads, and errors prominently visible.
 */
export function partitionToolDisplayItems(traces: ReadonlyArray<ToolTrace> | undefined): ToolDisplayItem[] {
  if (!traces || traces.length === 0) return []
  const items: ToolDisplayItem[] = []
  let idx = 0

  while (idx < traces.length) {
    const current = traces[idx]
    if (!isGroupableExploreTrace(current)) {
      items.push({ kind: 'single', id: current.id, trace: current })
      idx += 1
      continue
    }

    let end = idx + 1
    while (end < traces.length && isGroupableExploreTrace(traces[end])) {
      end += 1
    }

    const run = traces.slice(idx, end)
    if (run.length < 2) {
      items.push({ kind: 'single', id: current.id, trace: current })
    } else {
      let runningCount = 0
      let completedCount = 0
      let totalDurationMs = 0
      let earliestStartedAt: number | undefined
      for (const tr of run) {
        if (tr.status === 'running') runningCount += 1
        else completedCount += 1
        if (typeof tr.durationMs === 'number' && tr.durationMs > 0) {
          totalDurationMs += tr.durationMs
        }
        if (typeof tr.startedAt === 'number') {
          earliestStartedAt =
            earliestStartedAt === undefined ? tr.startedAt : Math.min(earliestStartedAt, tr.startedAt)
        }
      }
      const { headline, activeDetail } = buildExploreGroupSummary(run)
      items.push({
        kind: 'explore_group',
        id: `grp_${run[0].id}`,
        traces: run,
        isRunning: runningCount > 0,
        runningCount,
        completedCount,
        totalDurationMs,
        earliestStartedAt,
        headline,
        activeDetail,
      })
    }
    idx = end
  }

  return items
}

const BARE_BACKTICK_OPENING_FENCE_RE = /^[ ]{0,3}`{3,}[^`\r\n]*\r?\n?$/
const BARE_TILDE_OPENING_FENCE_RE = /^[ ]{0,3}~{3,}[^\r\n]*\r?\n?$/

/**
 * True when a fenced code block contains only its opening fence line (e.g. "```", "```ts", "```ts\n")
 * and no body or closing fence yet. Suppressing this while streaming avoids flashing an empty box.
 */
export function isBareOpeningCodeFence(blockText: string): boolean {
  if (!blockText) return false
  return (
    BARE_BACKTICK_OPENING_FENCE_RE.test(blockText) ||
    BARE_TILDE_OPENING_FENCE_RE.test(blockText)
  )
}

function isTraceRunning(trace: ToolTrace): boolean {
  return trace.status === 'running'
}

/**
 * True when an assistant message is still streaming but the tail is awaiting new model tokens:
 * - No running tool or subagent right now; AND
 * - Either no visible text has arrived at all, OR a tools/subagents step finished at the tail
 *   and the next step's text block hasn't started yet!
 */
export function isAwaitingModelOutput(
  msg: Pick<ChatMessage, 'streaming' | 'content' | 'toolTraces' | 'subagents' | 'blocks'>,
  hasVisibleContent = Boolean(msg.content),
): boolean {
  if (!msg.streaming) return false
  if (msg.toolTraces?.some(isTraceRunning)) return false
  if (msg.subagents?.some((s) => s.status === 'running')) return false
  if (!hasVisibleContent) return true
  if (Array.isArray(msg.blocks) && msg.blocks.length > 0) {
    const lastBlock = msg.blocks[msg.blocks.length - 1]
    if (lastBlock.kind !== 'text' || !lastBlock.content.trim()) {
      return true
    }
  }
  return false
}
