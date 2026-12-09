<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, reactive, ref, watch } from 'vue'
import {
  Activity,
  AlertCircle,
  ArrowDown,
  ArrowUp,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Circle,
  Coins,
  Copy,
  FileText,
  FolderOpen,
  FolderPlus,
  ListTodo,
  Loader2,
  MessageSquare,
  Mic,
  MicOff,
  MinusCircle,
  PanelRight,
  Pencil,
  RotateCw,
  ScanText,
  Shield,
  Sparkles,
  Square,
  User,
  X,
  XCircle,
  Zap,
} from 'lucide-vue-next'
import { rpc } from '@/bridge/rpc'
import { useAppStore } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'
import { useChatStore } from '@/stores/chat'
import { useWorkspaceStore } from '@/stores/workspace'
import { useExtensionsStore } from '@/stores/extensions'
import {
  finalizeStreamBlocks,
  renderStreamingMarkdown,
  type MarkdownSegment,
} from '@/utils/markdown'
import type {
  ChatImageAttachment,
  ChatMessage,
  FsEntry,
  OcrResult,
  PermissionMode,
  VoiceFinalPayload,
  VoiceLevelPayload,
  VoicePartialPayload,
  VoiceStatePayload,
  WorkMode,
} from '@/bridge/types'
import ToolCallCard from './ToolCallCard.vue'
import ToolActivityGroup from './ToolActivityGroup.vue'
import SubagentGroup from './SubagentGroup.vue'
import ThinkingBlock from './ThinkingBlock.vue'
import LiveTurnTimer from './LiveTurnTimer.vue'
import A2uiSurface from './A2uiSurface.vue'
import BrandMark from './BrandMark.vue'
import {
  isAwaitingModelOutput,
  isBareOpeningCodeFence,
  partitionToolDisplayItems,
  type ToolDisplayItem,
} from '@/utils/toolCardFormat'
import { nextStickToBottom, stepLerpScrollTop } from '@/utils/scrollFollow'
import { formatModelDisplayName, inferModelCapabilityTag } from '@/utils/modelDisplay'
import { hasActiveThinkingBlock, resolveTurnBlocks } from '@/utils/turnTimeline'
import { isPlanChecklistCompleted, resolvePlanChecklistExpanded } from '@/utils/planChecklist'

const appStore = useAppStore()
const authStore = useAuthStore()
const chatStore = useChatStore()
const workspaceStore = useWorkspaceStore()
const extStore = useExtensionsStore()

const inputText = ref('')
const pendingImages = ref<ChatImageAttachment[]>([])
const isDragOver = ref(false)
const planExpanded = ref(!isPlanChecklistCompleted(chatStore.activePlanSteps))
const workspaceTab = ref<'chat' | 'traces'>('chat')
const textareaRef = ref<HTMLTextAreaElement | null>(null)

// Voice (sherpa-onnx + Silero VAD) & Local OCR (SimdPaddleOCR)
const voiceRecording = ref(false)
const voiceDownloading = ref(false)
const voiceAutoSend = ref(false)
const voicePartialText = ref('')
const voiceLevel = ref(0)
const ocrLoading = ref(false)
const unsubVoice: Array<() => void> = []
const streamSegmentCache = new Map<
  string,
  {
    source: string
    streaming: boolean
    segments: MarkdownSegment[]
    visibleSegments: MarkdownSegment[]
  }
>()

const expandedCodeBlocks = reactive<Record<string, boolean>>({})
const expandedCodeVersion = ref(0)
const copiedMsgId = ref<string | null>(null)
let copiedMsgTimer: ReturnType<typeof setTimeout> | null = null
let findFilesDebounceTimer: ReturnType<typeof setTimeout> | null = null
let findFilesSeq = 0
let lastComposerCompositionEndAt: number | null = null

interface CachedAssistantTurnView {
  stamp: string
  content: string
  blocks: ReturnType<typeof resolveTurnBlocks>
  toolItemsByBlockId: Record<string, ToolDisplayItem[]>
  segmentsByBlockId: Record<string, MarkdownSegment[]>
  a2uiSurfaces: unknown[]
  isTailStreamingText: boolean
  showAwaitingDots: boolean
}

const assistantTurnViewCache = new Map<string, CachedAssistantTurnView>()

function storeCachedSegments(
  cacheKey: string,
  source: string,
  streaming: boolean,
  rawSegments: MarkdownSegment[],
): MarkdownSegment[] {
  const visibleSegments = streaming
    ? rawSegments.filter(
        (seg, idx) =>
          !(
            idx === rawSegments.length - 1 &&
            !seg.frozen &&
            seg.isCodeBlock &&
            isBareOpeningCodeFence(seg.text)
          ),
      )
    : rawSegments

  streamSegmentCache.set(cacheKey, {
    source,
    streaming,
    segments: rawSegments,
    visibleSegments,
  })
  if (streamSegmentCache.size > 600) {
    const oldestKey = streamSegmentCache.keys().next().value
    if (oldestKey) streamSegmentCache.delete(oldestKey)
  }
  return visibleSegments
}

function getMessageMarkdownSegments(msg: ChatMessage): MarkdownSegment[] {
  if (!msg.content) {
    streamSegmentCache.delete(msg.id)
    return []
  }
  const streaming = Boolean(msg.streaming)
  const cached = streamSegmentCache.get(msg.id)
  if (cached && cached.source === msg.content && cached.streaming === streaming) {
    // Refresh LRU order on hit so >600 messages never thrash FIFO eviction
    streamSegmentCache.delete(msg.id)
    streamSegmentCache.set(msg.id, cached)
    return cached.visibleSegments
  }

  const result = streaming
    ? renderStreamingMarkdown(msg.content, {
        streaming: true,
        previousSegments: cached?.segments,
      })
    : finalizeStreamBlocks(msg.content, cached?.segments)

  return storeCachedSegments(msg.id, msg.content, streaming, result.segments)
}

function getBlockMarkdownSegments(
  msg: ChatMessage,
  blockId: string,
  blockContent: string,
  isTrailingBlock: boolean,
): MarkdownSegment[] {
  const cacheKey = `${msg.id}::${blockId}`
  if (!blockContent) {
    streamSegmentCache.delete(cacheKey)
    return []
  }
  const streaming = Boolean(msg.streaming) && isTrailingBlock
  const cached = streamSegmentCache.get(cacheKey)
  if (cached && cached.source === blockContent && cached.streaming === streaming) {
    streamSegmentCache.delete(cacheKey)
    streamSegmentCache.set(cacheKey, cached)
    return cached.visibleSegments
  }
  const result = streaming
    ? renderStreamingMarkdown(blockContent, {
        streaming: true,
        previousSegments: cached?.segments,
      })
    : finalizeStreamBlocks(blockContent, cached?.segments)
  return storeCachedSegments(cacheKey, blockContent, streaming, result.segments)
}

function getMessageStamp(msg: ChatMessage): string {
  const trs = msg.toolTraces
  const blks = msg.blocks
  const subs = msg.subagents
  return [
    msg.content.length,
    msg.streaming ? 1 : 0,
    msg.error || '',
    msg.interrupted ? 1 : 0,
    msg.usageSummary?.stepCount ?? 0,
    msg.a2uiSurfaces?.length ?? 0,
    trs
      ? trs.map((t) => `${t.status[0]}${t.output?.length ?? 0}:${t.durationMs ?? ''}${t.undone ? 'u' : ''}`).join(',')
      : '',
    blks
      ? blks
          .map((b) =>
            b.kind === 'thinking'
              ? `k${b.active ? 1 : 0}:${b.content.length}:${b.durationMs ?? ''}`
              : b.kind === 'text'
                ? `t${b.content.length}`
                : b.kind,
          )
          .join(',')
      : '',
    subs ? subs.map((s) => `${s.status[0]}${s.latestStep ?? ''}`).join(',') : '',
  ].join('|')
}

function getRenderedAssistantView(msg: ChatMessage): CachedAssistantTurnView {
  const stamp = getMessageStamp(msg)
  const cached = assistantTurnViewCache.get(msg.id)
  if (cached && cached.stamp === stamp && cached.content === msg.content) {
    assistantTurnViewCache.delete(msg.id)
    assistantTurnViewCache.set(msg.id, cached)
    return cached
  }

  const blocks = resolveTurnBlocks(msg)
  const toolItemsByBlockId: Record<string, ToolDisplayItem[]> = {}
  const segmentsByBlockId: Record<string, MarkdownSegment[]> = {}
  let hasVisibleText = false

  for (let i = 0; i < blocks.length; i += 1) {
    const blk = blocks[i]
    if (blk.kind === 'tools' && blk.traces.length > 0) {
      toolItemsByBlockId[blk.id] = partitionToolDisplayItems(blk.traces)
    } else if (blk.kind === 'text') {
      const isTrailing = i === blocks.length - 1
      const segs =
        !Array.isArray(msg.blocks) || msg.blocks.length === 0
          ? getMessageMarkdownSegments(msg)
          : getBlockMarkdownSegments(msg, blk.id, blk.content, isTrailing)
      segmentsByBlockId[blk.id] = segs
      if (segs.length > 0) {
        hasVisibleText = true
      }
    }
  }

  const lastBlk = blocks[blocks.length - 1]
  const isTailStreamingText = Boolean(
    msg.streaming &&
      lastBlk &&
      lastBlk.kind === 'text' &&
      (segmentsByBlockId[lastBlk.id]?.length ?? 0) > 0,
  )
  const showAwaitingDots =
    !hasActiveThinkingBlock(msg) && isAwaitingModelOutput(msg, hasVisibleText)

  const computedView: CachedAssistantTurnView = {
    stamp,
    content: msg.content,
    blocks,
    toolItemsByBlockId,
    segmentsByBlockId,
    a2uiSurfaces: getMessageA2uiSurfaces(msg),
    isTailStreamingText,
    showAwaitingDots,
  }

  assistantTurnViewCache.set(msg.id, computedView)
  if (assistantTurnViewCache.size > 300) {
    const oldestKey = assistantTurnViewCache.keys().next().value
    if (oldestKey) assistantTurnViewCache.delete(oldestKey)
  }
  return computedView
}

function getThinkingStatusLabel(msg: ChatMessage): string {
  const count = msg.toolTraces?.length ?? 0
  if (count > 0) {
    return `正在综合 ${count} 项执行结果…`
  }
  if (msg.subagents && msg.subagents.length > 0) {
    return '正在汇总子代理分析结果…'
  }
  return '正在思考…'
}

function toggleCodeBlockExpand(segKey: string): void {
  expandedCodeBlocks[segKey] = !expandedCodeBlocks[segKey]
  expandedCodeVersion.value += 1
}

function copyMessageContent(msg: ChatMessage): void {
  if (!msg.content) return
  navigator.clipboard
    ?.writeText(msg.content)
    .then(() => {
      copiedMsgId.value = msg.id
      if (copiedMsgTimer !== null) clearTimeout(copiedMsgTimer)
      copiedMsgTimer = setTimeout(() => {
        if (copiedMsgId.value === msg.id) copiedMsgId.value = null
      }, 1500)
    })
    .catch(() => {})
}

function editUserMessageInComposer(msg: ChatMessage): void {
  inputText.value = msg.content
  nextTick(() => {
    autoResize()
    textareaRef.value?.focus()
  })
}

const latestAssistantMessageId = computed<string | null>(() => {
  const list = chatStore.activeMessages
  for (let i = list.length - 1; i >= 0; i -= 1) {
    if (list[i].role === 'assistant') {
      return list[i].id
    }
  }
  return null
})

function isLatestAssistantMessage(msg: ChatMessage): boolean {
  return latestAssistantMessageId.value === msg.id
}

const A2UI_DEDICATED_TOOLS = new Set(['a2ui_render', 'render_a2ui', 'a2ui.render'])

function getMessageA2uiSurfaces(msg: ChatMessage): unknown[] {
  const surfaces: unknown[] = []
  if (Array.isArray(msg.a2uiSurfaces)) {
    for (const s of msg.a2uiSurfaces) {
      if (s !== null && s !== undefined) surfaces.push(s)
    }
  }
  if (Array.isArray(msg.toolTraces)) {
    for (const trace of msg.toolTraces) {
      if (!A2UI_DEDICATED_TOOLS.has(trace.toolName) || !trace.output) continue
      if (trace.status !== 'success' && trace.status !== 'completed') continue
      try {
        const parsed = JSON.parse(trace.output) as unknown
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const rec = parsed as Record<string, unknown>
          const candidate =
            !('rootId' in rec) &&
            !('root' in rec) &&
            rec.surface &&
            typeof rec.surface === 'object' &&
            !Array.isArray(rec.surface)
              ? rec.surface
              : parsed
          surfaces.push(candidate)
        }
      } catch {
        // Ignore malformed A2UI tool output
      }
    }
  }
  return surfaces
}

function handleDocumentDragOver(e: DragEvent): void {
  e.preventDefault()
  if (e.dataTransfer) {
    e.dataTransfer.dropEffect = 'copy'
  }
}

function handleDocumentDrop(e: DragEvent): void {
  const alreadyHandled = e.defaultPrevented
  e.preventDefault()
  isDragOver.value = false
  if (alreadyHandled) return
  void processDroppedDataTransfer(e.dataTransfer)
}

async function processDroppedDataTransfer(dt: DataTransfer | null | undefined): Promise<void> {
  if (!dt) return
  const grantToken = dt.getData?.('application/x-workfunny-grant-token') || ''
  if (grantToken) {
    try {
      const attachedPath = await chatStore.attachExternalFile(grantToken)
      if (attachedPath) {
        appStore.showToast(`已附加外部只读文件：${attachedPath.split(/[\\/]/).pop() || attachedPath}`)
      }
    } catch (err) {
      appStore.showToast(err instanceof Error ? err.message : '附加外部文件失败')
    }
  }
  const files = dt.files
  if (files && files.length > 0) {
    const fileList = Array.from(files)
    if (rpc.supportsAdditionalObjects) {
      try {
        const res = await rpc.issueDragDropGrants(fileList)
        for (const grant of res?.grants ?? []) {
          const attachedPath = await chatStore.attachExternalFile(grant.grantToken)
          if (attachedPath) {
            appStore.showToast(`已附加外部只读文件：${grant.fileName || attachedPath}`)
          }
        }
      } catch (err) {
        appStore.showToast(err instanceof Error ? err.message : '附加拖入文件失败')
      }
    }
    readImageFiles(fileList)
  }
}

const waveBarHeights = computed(() => {
  const base = Math.max(0.18, voiceLevel.value)
  return [0.55, 0.9, 1.0, 0.78, 0.5].map((w) => Math.max(4, Math.round(4 + base * w * 14)))
})

onMounted(() => {
  document.addEventListener('dragover', handleDocumentDragOver)
  document.addEventListener('drop', handleDocumentDrop)
  window.addEventListener('keydown', handleGlobalKeyDownEscape)

  unsubVoice.push(
    rpc.on<{ grantToken?: string; fileName?: string }>('host.fileDropped', async (p) => {
      if (!p?.grantToken) return
      try {
        const attachedPath = await chatStore.attachExternalFile(p.grantToken)
        if (attachedPath) {
          appStore.showToast(`已附加外部只读文件：${p.fileName || attachedPath}`)
        }
      } catch (err) {
        appStore.showToast(err instanceof Error ? err.message : '附加拖入文件失败')
      }
    }),
    rpc.on<VoicePartialPayload>('voice.partial', (p) => {
      if (p?.text) {
        voicePartialText.value = p.text
      }
    }),
    rpc.on<VoiceFinalPayload>('voice.final', (p) => {
      voicePartialText.value = ''
      if (p?.text) {
        inputText.value = inputText.value ? `${inputText.value.trimEnd()} ${p.text}` : p.text
        nextTick(autoResize)
        if (p.autoSend || voiceAutoSend.value) {
          void handleSend()
        }
      }
    }),
    rpc.on<VoiceLevelPayload>('voice.level', (p) => {
      if (typeof p?.level === 'number') {
        voiceLevel.value = p.level
      }
    }),
    rpc.on<VoiceStatePayload>('voice.state', (p) => {
      if (!p) return
      voiceRecording.value = Boolean(p.isRecording)
      voiceDownloading.value = p.state === 'downloading'
      if (!p.isRecording) {
        voiceLevel.value = 0
      }
      if (p.state === 'error' && p.message) {
        appStore.showToast(`语音识别异常：${p.message}`)
      }
    }),
  )
})

onUnmounted(() => {
  cancelScrollChase()
  if (copiedMsgTimer !== null) {
    clearTimeout(copiedMsgTimer)
    copiedMsgTimer = null
  }
  if (findFilesDebounceTimer !== null) {
    clearTimeout(findFilesDebounceTimer)
    findFilesDebounceTimer = null
  }
  document.removeEventListener('dragover', handleDocumentDragOver)
  document.removeEventListener('drop', handleDocumentDrop)
  window.removeEventListener('keydown', handleGlobalKeyDownEscape)
  for (const off of unsubVoice) {
    off()
  }
  if (voiceRecording.value) {
    void rpc.call('voice.stop').catch(() => {})
  }
})

async function toggleVoiceInput(): Promise<void> {
  if (voiceRecording.value) {
    await rpc.call('voice.stop').catch(() => {})
    voiceRecording.value = false
    return
  }
  try {
    await rpc.call('voice.start', { autoSend: voiceAutoSend.value }, 600_000)
    voiceRecording.value = true
  } catch (err) {
    voiceRecording.value = false
    voiceDownloading.value = false
    appStore.showToast(err instanceof Error ? err.message : '启动离线语音输入失败')
  }
}

async function runOcrOnPendingImage(img: ChatImageAttachment): Promise<void> {
  if (ocrLoading.value) return
  ocrLoading.value = true
  try {
    const res = await rpc.call<OcrResult>('ocr.recognize', {
      imageDataUrl: img.dataUrl,
      autoDownloadModel: true,
    }, 600_000)
    if (res?.text) {
      const prefix = inputText.value.trim() ? `${inputText.value.trimEnd()}\n\n` : ''
      inputText.value = `${prefix}【图片 OCR 识别（${img.name}）】\n${res.text}`
      nextTick(() => {
        autoResize()
        textareaRef.value?.focus()
      })
      appStore.showToast(`本地 OCR 识别完成（${res.durationMs} ms）`)
    } else {
      appStore.showToast('未在图片中识别到文字')
    }
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '本地 OCR 识别失败')
  } finally {
    ocrLoading.value = false
  }
}

function formatTokens(n: number): string {
  if (n >= 1000) return `${(n / 1000).toFixed(1)}K`
  return String(n)
}

const sessionTotals = computed(() => {
  const logs = chatStore.activeUsageLogs
  let prompt = 0
  let completion = 0
  let cached = 0
  let durationMs = 0
  let credits = 0
  for (const l of logs) {
    prompt += l.promptTokens
    completion += l.completionTokens
    cached += l.cachedTokens
    durationMs += l.durationMs
    credits += l.estimatedCredits
  }
  return {
    steps: logs.length,
    prompt,
    completion,
    cached,
    durationMs,
    credits: Number(credits.toFixed(2)),
  }
})

const maxStepDuration = computed(() => {
  const max = Math.max(1, ...chatStore.activeUsageLogs.map((l) => l.durationMs || 1))
  return max
})

const workModeOptions: Array<{ id: WorkMode; label: string; desc: string }> = [
  { id: 'standard', label: '智能体模式', desc: '启用全套工具：读写文件、生成 Office、检索与执行命令' },
  { id: 'plan', label: '规划模式', desc: '仅只读调研并给出分步方案，批准后再动手执行' },
  { id: 'ask', label: '纯问答', desc: '不挂载本地工具，轻量纯对话、响应最快且最省积分' },
]
const currentWorkModeLabel = computed(
  () => workModeOptions.find((w) => w.id === chatStore.workMode)?.label || '智能体模式',
)
const showPermissionControl = computed(() => chatStore.workMode === 'standard')
const scrollContainerRef = ref<HTMLElement | null>(null)
// Auto-follow only while the user stays near the bottom; scrolling up pauses it.
const stickToBottom = ref(true)
let lastMessageScrollTop = 0
let scrollChaseRaf: number | null = null

function cancelScrollChase(): void {
  if (scrollChaseRaf !== null && typeof cancelAnimationFrame === 'function') {
    cancelAnimationFrame(scrollChaseRaf)
    scrollChaseRaf = null
  }
}

function prefersReducedMotion(): boolean {
  return typeof window !== 'undefined' && Boolean(window.matchMedia?.('(prefers-reduced-motion: reduce)').matches)
}

function scrollToLatest(behavior: ScrollBehavior = 'auto'): void {
  cancelScrollChase()
  stickToBottom.value = true
  const el = scrollContainerRef.value
  if (!el) return
  if (behavior === 'smooth' && !prefersReducedMotion() && typeof el.scrollTo === 'function') {
    el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' })
  } else {
    el.scrollTop = el.scrollHeight
  }
  lastMessageScrollTop = el.scrollTop
}

function chaseScrollToBottom(): void {
  if (!stickToBottom.value) return
  const el = scrollContainerRef.value
  if (!el) return
  if (prefersReducedMotion() || typeof requestAnimationFrame !== 'function') {
    el.scrollTop = el.scrollHeight
    lastMessageScrollTop = el.scrollTop
    return
  }
  if (scrollChaseRaf !== null) return

  const step = (): void => {
    scrollChaseRaf = null
    const container = scrollContainerRef.value
    if (!container || !stickToBottom.value) return
    const target = Math.max(0, container.scrollHeight - container.clientHeight)
    const prevTop = container.scrollTop
    const { next, settled } = stepLerpScrollTop(prevTop, target)
    container.scrollTop = settled ? container.scrollHeight : next
    lastMessageScrollTop = container.scrollTop
    // Guard against fractional DPI clamping (< 0.5px movement) so rAF never spins forever
    if (!settled && stickToBottom.value && Math.abs(container.scrollTop - prevTop) >= 0.5) {
      scrollChaseRaf = requestAnimationFrame(step)
    }
  }
  scrollChaseRaf = requestAnimationFrame(step)
}

function handleMessageWheel(e: WheelEvent): void {
  if (e.deltaY < -2) {
    cancelScrollChase()
    const el = scrollContainerRef.value
    if (el && el.scrollHeight > el.clientHeight + 2) {
      stickToBottom.value = false
    }
  }
}

function handleMessageScroll(): void {
  const el = scrollContainerRef.value
  if (!el) return
  const nextStick = nextStickToBottom(stickToBottom.value, lastMessageScrollTop, el)
  if (!nextStick) {
    cancelScrollChase()
  }
  stickToBottom.value = nextStick
  lastMessageScrollTop = el.scrollTop
}
const modelMenuOpen = ref(false)
const permMenuOpen = ref(false)
const wsMenuOpen = ref(false)
const workModeMenuOpen = ref(false)
const expertMenuOpen = ref(false)
const skillMenuOpen = ref(false)
const anyComposerOverlayOpen = computed(
  () =>
    showCommandPopover.value ||
    modelMenuOpen.value ||
    permMenuOpen.value ||
    wsMenuOpen.value ||
    workModeMenuOpen.value ||
    expertMenuOpen.value ||
    skillMenuOpen.value,
)
const expertSearchQuery = ref('')
const quickCmdSearch = ref('')
const quickCmdCat = ref<'office' | 'dev' | 'skills' | 'plugin'>('office')
const quickCmdSub = ref('Excel 表格')

interface QuickCmdItem {
  id: string
  cat: 'office' | 'dev' | 'skills' | 'plugin'
  sub: string
  title: string
  desc: string
  prompt: string
}

const fallbackQuickCmdCatalog: QuickCmdItem[] = [
  { id: 'o-xl-1', cat: 'office', sub: 'Excel 表格', title: '检验表整理成趋势与周报', desc: '解析多 Sheet 检验表，输出良率趋势与异常批次', prompt: '请读取当前工作区的 Excel 检验表，统计各批次良率趋势、定位异常记录，并生成一份结构化周报。' },
  { id: 'o-xl-2', cat: 'office', sub: 'Excel 表格', title: '原表保留样式追加数据', desc: '在不破坏公式与格式的前提下更新单元格', prompt: '请帮我检查工作区中的 Excel 模板，保留原有样式和公式，将最新数据追加写入到指定工作表中。' },
  { id: 'o-xl-3', cat: 'office', sub: 'Excel 表格', title: '多表合并与数据清洗', desc: '去重、核对差异并输出汇总表', prompt: '请扫描工作区中的 Excel 文件，完成数据清洗、去重与核对，并输出一份新的汇总 Excel 表格。' },
  { id: 'o-doc-1', cat: 'office', sub: 'Word 文档', title: '商务合同条款核对', desc: '排查付款周期、违约责任与隐藏风险点', prompt: '请阅读工作区中的 Word/PDF 合同文件，重点核对付款条件、交付周期与违约条款，列出风险点与修改建议。' },
  { id: 'o-doc-2', cat: 'office', sub: 'Word 文档', title: '会议纪要转正式汇报', desc: '生成规范可编辑的 .docx 报告', prompt: '请根据当前资料整理一份结构清晰、带多级标题的正式项目汇报，并导出为 Word (.docx) 文档。' },
  { id: 'o-ppt-1', cat: 'office', sub: 'PPT 汇报', title: '生成经营复盘 PPT', desc: '自动提炼核心指标并输出原生 .pptx', prompt: '请根据工作区里的业务数据与文档，提炼核心结论，生成一份 8-10 页的原生可编辑 PPT (.pptx) 汇报。' },
  { id: 'o-ocr-1', cat: 'office', sub: 'OCR 识图', title: '扫描件 / 发票本地识别', desc: '调用本地离线 OCR 提取文字并入表', prompt: '请使用本地 OCR 识别工作区中的图片或扫描版 PDF 单据，提取关键字段并整理成表格。' },
  { id: 'd-arch-1', cat: 'dev', sub: '架构分析', title: '阅读项目并评估进度', desc: '结合 AST 与全文检索快速梳理核心模块', prompt: '请先检索当前工作区目录结构与关键文档，评估项目当前进度、核心模块边界与潜在技术债。' },
  { id: 'd-arch-2', cat: 'dev', sub: '架构分析', title: '梳理接口契约与调用链', desc: '定位关键类/方法定义与上下游依赖', prompt: '请使用 AST 大纲与全文检索，帮我梳理当前项目的核心接口调用链和数据流向。' },
  { id: 'd-rev-1', cat: 'dev', sub: '代码审查', title: '审查近期改动与安全隐患', desc: '检查并发、空指针、权限边界与性能', prompt: '请检查当前工作区最近的代码改动，重点审查安全性、边界条件、性能瓶颈并给出最小修改建议。' },
  { id: 'd-fix-1', cat: 'dev', sub: '排障重构', title: 'Plan 模式先规划再重构', desc: '先输出分步方案，批准后再动手修改', prompt: '请先只读调研需要重构的模块，制定清晰的分步实施计划并列出涉及文件和测试方案，等我批准后再修改。' },
  { id: 'd-fix-2', cat: 'dev', sub: '排障重构', title: '运行构建与单元测试自检', desc: '自动执行编译测试并定位失败原因', prompt: '请在当前工作区运行项目构建和单元测试，如果存在失败项请精准定位根因并给出修复方案。' },
]

const dynamicQuickCmdCatalog = computed<QuickCmdItem[]>(() => {
  if (extStore.quickCommands.length > 0) {
    return extStore.quickCommands.map((c) => {
      const cat = c.category === 'office' || c.category === 'dev' || c.category === 'skills' ? c.category : 'plugin'
      return {
        id: c.id,
        cat,
        sub: c.subCategory || (cat === 'plugin' ? c.sourcePluginId : '默认'),
        title: c.title,
        desc: c.description,
        prompt: c.prompt,
      }
    })
  }
  return fallbackQuickCmdCatalog
})

const pluginQuickCmdCount = computed(() => dynamicQuickCmdCatalog.value.filter((c) => c.cat === 'plugin').length)

const quickCmdSubTabs = computed(() => {
  if (quickCmdCat.value === 'skills') return []
  const subs = dynamicQuickCmdCatalog.value
    .filter((item) => item.cat === quickCmdCat.value && Boolean(item.sub))
    .map((item) => item.sub)
  return Array.from(new Set(subs))
})

function selectQuickCmdCat(cat: 'office' | 'dev' | 'skills' | 'plugin'): void {
  quickCmdCat.value = cat
  if (cat === 'office') quickCmdSub.value = 'Excel 表格'
  else if (cat === 'dev') quickCmdSub.value = '架构分析'
  else if (cat === 'plugin') quickCmdSub.value = dynamicQuickCmdCatalog.value.find((i) => i.cat === 'plugin')?.sub ?? ''
  else quickCmdSub.value = ''
}

const filteredQuickCmds = computed(() => {
  const q = quickCmdSearch.value.trim().toLowerCase()
  const catalog = dynamicQuickCmdCatalog.value
  if (quickCmdCat.value === 'skills' && extStore.quickCommands.length === 0) {
    return extStore.skills
      .filter((s) => !q || s.name.toLowerCase().includes(q) || (s.description || '').toLowerCase().includes(q))
      .map((s) => ({
        id: `sk-${s.name}`,
        title: `/${s.name}`,
        desc: s.description || '点击填入技能指令',
        prompt: `/${s.name} `,
      }))
  }
  return catalog
    .filter((item) => {
      if (q) {
        return item.title.toLowerCase().includes(q) || item.desc.toLowerCase().includes(q) || item.sub.toLowerCase().includes(q)
      }
      return item.cat === quickCmdCat.value && (!quickCmdSub.value || item.sub === quickCmdSub.value)
    })
})

function applyQuickCmd(promptText: string): void {
  inputText.value = promptText
  skillMenuOpen.value = false
  nextTick(() => {
    autoResize()
    textareaRef.value?.focus()
  })
}

function closeAllComposerMenus(): void {
  modelMenuOpen.value = false
  permMenuOpen.value = false
  wsMenuOpen.value = false
  workModeMenuOpen.value = false
  expertMenuOpen.value = false
  skillMenuOpen.value = false
}

const modelsRefreshing = ref(false)
let lastModelsFetchAt = 0

async function refreshModelsCatalog(silent = false): Promise<void> {
  if (modelsRefreshing.value) return
  modelsRefreshing.value = true
  try {
    await authStore.fetchModels()
    lastModelsFetchAt = Date.now()
    if (!silent) {
      appStore.showToast(`已刷新模型列表（共 ${availableModels.value.length} 个可用）`)
    }
  } finally {
    modelsRefreshing.value = false
  }
}

function toggleMenu(kind: 'ws' | 'perm' | 'workMode' | 'model'): void {
  const target =
    kind === 'ws' ? wsMenuOpen
    : kind === 'perm' ? permMenuOpen
    : kind === 'workMode' ? workModeMenuOpen
    : modelMenuOpen
  const next = !target.value
  closeAllComposerMenus()
  target.value = next
  if (kind === 'model' && next && Date.now() - lastModelsFetchAt > 15_000) {
    void refreshModelsCatalog(true)
  }
}

async function toggleExpertMenu(): Promise<void> {
  const next = !expertMenuOpen.value
  closeAllComposerMenus()
  expertMenuOpen.value = next
  if (next) {
    if (extStore.experts.length === 0) void extStore.loadExperts()
    void extStore.loadCustomAgents()
    if (extStore.expertSeeds.length === 0) void extStore.loadExpertSeeds()
  }
}

async function toggleSkillMenu(): Promise<void> {
  const next = !skillMenuOpen.value
  closeAllComposerMenus()
  skillMenuOpen.value = next
  if (next && extStore.skills.length === 0) {
    void extStore.loadSkills()
  }
}

const allComposerExperts = computed(() => [
  ...extStore.customAgents.map((a) => ({
    id: a.id,
    name: a.name,
    category: a.source === 'workspace' ? '工作区子Agent' : '全局子Agent',
    desc: [
      a.description || '',
      a.allowedPaths?.length ? `目录: ${a.allowedPaths.join(', ')}` : '',
    ].filter(Boolean).join(' · '),
  })),
  ...extStore.experts.map((e) => ({ id: e.id, name: e.name, category: '自定义专家', desc: e.description || '' })),
  ...extStore.expertSeeds.map((s) => ({ id: s.id, name: s.name, category: s.category, desc: s.description })),
])

const filteredComposerExperts = computed(() => {
  const q = expertSearchQuery.value.trim().toLowerCase()
  const merged = allComposerExperts.value
  if (!q) return merged.slice(0, 30)
  return merged
    .filter((e) => e.name.toLowerCase().includes(q) || e.category.toLowerCase().includes(q) || e.desc.toLowerCase().includes(q))
    .slice(0, 30)
})

function selectComposerExpert(id: string | null, name: string | null): void {
  chatStore.setSessionExpert(id, name)
  expertMenuOpen.value = false
}
const atFiles = ref<FsEntry[]>([])
const activePopoverIndex = ref(0)
const popoverDismissed = ref(false)

const quickPrompts = [
  '整理工作区内的 Excel 检验表并输出趋势周报',
  '帮我分析当前工作区项目的架构与核心模块',
  '检查当前项目最近改动并给出优化建议',
]

const slashCommands = [
  { cmd: '/clear', label: '新建空白对话', insert: '' },
  { cmd: '/compact', label: '压缩当前会话上下文（保留进度与断点）', insert: '/compact' },
  { cmd: '/explain', label: '解释选中代码或逻辑', insert: '请详细解释以下内容：\n' },
  { cmd: '/refactor', label: '重构并优化代码结构', insert: '请帮我重构以下代码并说明改进点：\n' },
  { cmd: '/review', label: '审查代码质量与安全边界', insert: '请审查以下文件或代码的质量与潜在问题：\n' },
]

const permissionOptions: Array<{ id: PermissionMode; label: string; desc: string }> = [
  { id: 'default', label: '高危需确认', desc: '工作区内读写正常放行，高危命令或越界操作前弹窗确认' },
  { id: 'read_only', label: '仅只读查阅', desc: '仅允许读取与搜索，禁止修改文件与运行终端' },
  { id: 'accept_edits', label: '改稿免确认', desc: '工作区内文件编辑自动放行，终端命令仍需确认' },
  { id: 'auto_execute', label: '全自动放行', desc: '工作区内读写与常规命令均免确认，适合高频开发' },
]

const currentPermissionLabel = computed(
  () => permissionOptions.find((p) => p.id === chatStore.permissionMode)?.label || '高危需确认',
)

const activeTrigger = computed<'slash' | 'at' | null>(() => {
  if (popoverDismissed.value) return null
  const val = inputText.value
  if (val.startsWith('/')) return 'slash'
  const atMatch = val.match(/(?:^|\s)@([^\s]*)$/)
  if (atMatch) return 'at'
  return null
})

function isNoisyRepoFile(relPath: string): boolean {
  const norm = relPath.replace(/\\/g, '/').toLowerCase()
  return /(?:^|\/)(?:\.svn|\.git|node_modules|bin|obj)(?:\/|$)/.test(norm)
}

type PopoverItem =
  | { key: string; primary: string; secondary: string; kind: 'slash'; insert: string; group?: string }
  | { key: string; primary: string; secondary: string; kind: 'at-category'; insert: string; group: string; icon: 'session' | 'expert' | 'file' | 'plugin' }
  | { key: string; primary: string; secondary: string; kind: 'at-expert'; insert: string; expertId: string; expertName: string; group: string }
  | { key: string; primary: string; secondary: string; kind: 'at-session'; insert: string; group: string }
  | { key: string; primary: string; secondary: string; kind: 'at-plugin'; insert: string; group: string }
  | { key: string; primary: string; secondary: string; kind: 'at'; insert: string; group: string }

const popoverItems = computed<PopoverItem[]>(() => {
  if (activeTrigger.value === 'slash') {
    const q = inputText.value.trim().toLowerCase()
    const skillCommands = extStore.skills.map((s) => ({
      cmd: `/${s.name}`,
      label: s.description || '已安装技能',
      insert: `/${s.name} `,
    }))
    return [...slashCommands, ...skillCommands]
      .filter((item) => item.cmd.toLowerCase().includes(q) || item.label.toLowerCase().includes(q))
      .map((item) => ({
        key: item.cmd,
        primary: item.cmd,
        secondary: item.label,
        kind: 'slash' as const,
        insert: item.insert,
      }))
  }
  if (activeTrigger.value === 'at') {
    const atMatch = inputText.value.match(/(?:^|\s)@([^\s]*)$/)
    const raw = (atMatch?.[1] ?? '').trim()

    // Level 1: bare '@' -> categorized Browse / Plugins menu (Antigravity-style)
    if (!raw) {
      return [
        {
          key: 'cat:session',
          primary: '历史会话',
          secondary: '检索并引用历史对话上下文',
          kind: 'at-category',
          insert: '@session:',
          group: '浏览与切换',
          icon: 'session',
        },
        {
          key: 'cat:expert',
          primary: '行业专家',
          secondary: `从 ${allComposerExperts.value.length || 108}+ 行业与自定义专家中切换`,
          kind: 'at-category',
          insert: '@expert:',
          group: '浏览与切换',
          icon: 'expert',
        },
        {
          key: 'cat:file',
          primary: '工作区文件',
          secondary: '检索并引用当前工作区文件',
          kind: 'at-category',
          insert: '@file:',
          group: '浏览与切换',
          icon: 'file',
        },
        {
          key: 'cat:plugin',
          primary: '插件与技能',
          secondary: '引用已安装的扩展包、MCP 服务与技能',
          kind: 'at-category',
          insert: '@plugin:',
          group: '扩展与插件',
          icon: 'plugin',
        },
      ]
    }

    const colonIdx = raw.indexOf(':')
    const prefix = colonIdx > 0 ? raw.slice(0, colonIdx).toLowerCase() : ''
    const q = (colonIdx > 0 ? raw.slice(colonIdx + 1) : raw).trim().toLowerCase()
    const items: PopoverItem[] = []

    if (prefix === 'expert' || !prefix) {
      const limit = prefix === 'expert' ? 20 : 6
      items.push(
        ...allComposerExperts.value
          .filter((e) => !q || e.name.toLowerCase().includes(q) || e.category.toLowerCase().includes(q) || e.desc.toLowerCase().includes(q))
          .slice(0, limit)
          .map((e) => ({
            key: `expert:${e.id}`,
            primary: `@${e.name}`,
            secondary: `切换专家 · ${e.category}`,
            kind: 'at-expert' as const,
            insert: '',
            expertId: e.id,
            expertName: e.name,
            group: '行业专家',
          })),
      )
    }

    if (prefix === 'session' || !prefix) {
      const limit = prefix === 'session' ? 20 : 4
      items.push(
        ...chatStore.sessions
          .filter((s) => s.id !== chatStore.activeSessionId && (!q || (s.title || '').toLowerCase().includes(q)))
          .slice(0, limit)
          .map((s) => ({
            key: `session:${s.id}`,
            primary: s.title || '未命名对话',
            secondary: '引用历史会话',
            kind: 'at-session' as const,
            insert: `[参考历史会话: ${s.title || s.id} (#${s.id})] `,
            group: '历史会话',
          })),
      )
    }

    if (prefix === 'plugin' || !prefix) {
      const limit = prefix === 'plugin' ? 20 : 4
      const pluginEntries = [
        ...extStore.plugins.map((p) => ({
          id: `pack:${p.id}`,
          name: p.name,
          desc: p.installed ? '已安装能力包' : '内置能力包（可安装）',
          insert: `@${p.name} `,
        })),
        ...extStore.mcps.map((m) => ({
          id: `mcp:${m.name}`,
          name: m.name,
          desc: `MCP 服务 (${m.transport})`,
          insert: `@${m.name} `,
        })),
        ...extStore.skills.map((s) => ({
          id: `skill:${s.name}`,
          name: `/${s.name}`,
          desc: s.description || '已安装技能',
          insert: `/${s.name} `,
        })),
      ]
      items.push(
        ...pluginEntries
          .filter((p) => !q || p.name.toLowerCase().includes(q) || p.desc.toLowerCase().includes(q))
          .slice(0, limit)
          .map((p) => ({
            key: p.id,
            primary: p.name,
            secondary: p.desc,
            kind: 'at-plugin' as const,
            insert: p.insert,
            group: '插件与技能',
          })),
      )
    }

    if (prefix === 'file' || !prefix) {
      const limit = prefix === 'file' ? 25 : 8
      items.push(
        ...atFiles.value
          .filter((f) => !isNoisyRepoFile(f.relativePath))
          .slice(0, limit)
          .map((f) => ({
            key: f.path,
            primary: `@${f.relativePath}`,
            secondary: f.name,
            kind: 'at' as const,
            insert: `@${f.relativePath} `,
            group: '工作区文件',
          })),
      )
    }

    return items
  }
  return []
})

const showCommandPopover = computed(() => activeTrigger.value !== null && popoverItems.value.length > 0)

watch(
  () => inputText.value,
  (val) => {
    popoverDismissed.value = false
    activePopoverIndex.value = 0
    if (findFilesDebounceTimer !== null) {
      clearTimeout(findFilesDebounceTimer)
      findFilesDebounceTimer = null
    }
    const atMatch = val.match(/(?:^|\s)@([^\s]*)$/)
    if (atMatch) {
      if (extStore.experts.length === 0) void extStore.loadExperts()
      if (extStore.expertSeeds.length === 0) void extStore.loadExpertSeeds()
      if (extStore.plugins.length === 0) void extStore.loadPlugins()
      if (extStore.mcps.length === 0) void extStore.loadMcps()
      if (extStore.skills.length === 0) void extStore.loadSkills()
      const raw = atMatch[1] || ''
      const fileQuery = raw.toLowerCase().startsWith('file:') ? raw.slice(5) : raw
      if (raw && (!raw.includes(':') || raw.toLowerCase().startsWith('file:'))) {
        const seq = ++findFilesSeq
        findFilesDebounceTimer = setTimeout(async () => {
          findFilesDebounceTimer = null
          const found = await workspaceStore.findFiles(fileQuery)
          if (seq === findFilesSeq) {
            atFiles.value = found
          }
        }, 75)
      }
    }
  },
)

const availableModels = computed(() => {
  if (authStore.models.length > 0) return authStore.models
  return [
    { id: 'glm-5.3-high', displayName: 'GLM-5.3 High', creditMultiplier: 1.0, accessible: true },
    { id: 'deepseek-v3', displayName: 'DeepSeek V3', creditMultiplier: 0.8, accessible: true },
  ]
})

const currentModelName = computed(() => {
  if (authStore.autoModelMode !== false) {
    return '智能自动'
  }
  const found = availableModels.value.find((m) => m.id === authStore.selectedModelId)
  return found ? formatModelDisplayName(found) : authStore.selectedModelId
})

function handleGlobalKeyDownEscape(e: KeyboardEvent): void {
  if (e.key !== 'Escape') return
  if (anyComposerOverlayOpen.value) {
    e.stopPropagation()
    popoverDismissed.value = true
    closeAllComposerMenus()
  }
}

function autoResize(): void {
  const el = textareaRef.value
  if (!el) return
  if (typeof CSS !== 'undefined' && typeof CSS.supports === 'function' && CSS.supports('field-sizing', 'content')) {
    if (el.style.height) el.style.height = ''
    return
  }
  if (!el.value) {
    el.style.height = ''
    return
  }
  const prevScroll = el.scrollTop
  el.style.height = 'auto'
  el.style.height = `${Math.min(el.scrollHeight, 168)}px`
  el.scrollTop = prevScroll
}

function applyPopoverItem(item: PopoverItem): void {
  if (item.kind === 'slash') {
    if (item.key === '/clear') {
      inputText.value = ''
      void chatStore.createSession()
    } else if (item.key === '/compact') {
      inputText.value = ''
      void runManualCompact()
    } else {
      inputText.value = item.insert
    }
  } else if (item.kind === 'at-category') {
    inputText.value = inputText.value.replace(/(?:^|\s)@([^\s]*)$/, (m) => {
      const leadingSpace = m.startsWith(' ') ? ' ' : ''
      return `${leadingSpace}${item.insert}`
    })
    nextTick(() => {
      popoverDismissed.value = false
      activePopoverIndex.value = 0
      autoResize()
      textareaRef.value?.focus()
    })
    return
  } else if (item.kind === 'at-expert') {
    chatStore.setSessionExpert(item.expertId, item.expertName)
    inputText.value = inputText.value.replace(/(?:^|\s)@([^\s]*)$/, (m) => (m.startsWith(' ') ? ' ' : ''))
    appStore.showToast(`已切换至专家「${item.expertName}」`)
  } else {
    inputText.value = inputText.value.replace(/(?:^|\s)@([^\s]*)$/, (m) => {
      const leadingSpace = m.startsWith(' ') ? ' ' : ''
      return `${leadingSpace}${item.insert}`
    })
  }
  popoverDismissed.value = true
  nextTick(() => {
    autoResize()
    textareaRef.value?.focus()
  })
}

async function runManualCompact(): Promise<void> {
  try {
    const res = await chatStore.compactSession('manual')
    if (res?.compacted) {
      appStore.showToast(`已压缩上下文（${res.beforeTokens} → ${res.afterTokens} tok）`)
    } else {
      appStore.showToast('当前上下文无需压缩')
    }
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '上下文压缩失败')
  }
}

async function handleSend(): Promise<void> {
  if (chatStore.isStreaming) {
    await chatStore.abort()
    return
  }
  const text = inputText.value.trim()
  if (text === '/compact') {
    inputText.value = ''
    nextTick(autoResize)
    await runManualCompact()
    return
  }
  const imgs = [...pendingImages.value]
  if (!text && imgs.length === 0) return
  inputText.value = ''
  pendingImages.value = []
  nextTick(autoResize)
  await chatStore.sendMessage(text, imgs)
}

function readImageFiles(files: File[]): void {
  const allowed = ['image/png', 'image/jpeg', 'image/webp', 'image/gif']
  for (const file of files) {
    if (!allowed.includes(file.type) && !file.type.startsWith('image/')) continue
    if (pendingImages.value.length >= 4) {
      appStore.showToast('单次最多附加 4 张图片')
      break
    }
    const reader = new FileReader()
    reader.onload = () => {
      if (typeof reader.result === 'string') {
        pendingImages.value.push({
          name: file.name || `image-${Date.now()}.png`,
          mimeType: file.type || 'image/png',
          dataUrl: reader.result,
        })
      }
    }
    reader.readAsDataURL(file)
  }
}

function onPaste(e: ClipboardEvent): void {
  const items = e.clipboardData?.items
  if (!items) return
  const imgs: File[] = []
  for (let i = 0; i < items.length; i++) {
    const item = items[i]
    if (item.kind === 'file' && item.type.startsWith('image/')) {
      const f = item.getAsFile()
      if (f) imgs.push(f)
    }
  }
  if (imgs.length > 0) {
    e.preventDefault()
    readImageFiles(imgs)
  }
}

function onDrop(e: DragEvent): void {
  e.preventDefault()
  isDragOver.value = false
  void processDroppedDataTransfer(e.dataTransfer)
}

function removeImage(idx: number): void {
  pendingImages.value.splice(idx, 1)
}

async function approvePlan(clearContext = false): Promise<void> {
  await chatStore.approvePlan(clearContext)
}

async function revisePlan(): Promise<void> {
  await chatStore.rejectPlan('用户要求修改计划')
  inputText.value = '请调整计划：'
  nextTick(() => {
    autoResize()
    textareaRef.value?.focus()
  })
}

function onComposerCompositionEnd(e: CompositionEvent): void {
  lastComposerCompositionEndAt = e.timeStamp
}

function isImeConfirmingEnter(e: KeyboardEvent): boolean {
  if (e.isComposing || e.keyCode === 229) return true
  if (
    lastComposerCompositionEndAt !== null &&
    Math.abs(e.timeStamp - lastComposerCompositionEndAt) < 50
  ) {
    return true
  }
  return false
}

function onKeyDown(e: KeyboardEvent): void {
  if (showCommandPopover.value) {
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      activePopoverIndex.value = (activePopoverIndex.value + 1) % popoverItems.value.length
      return
    }
    if (e.key === 'ArrowUp') {
      e.preventDefault()
      activePopoverIndex.value =
        (activePopoverIndex.value - 1 + popoverItems.value.length) % popoverItems.value.length
      return
    }
    if (e.key === 'Enter' || e.key === 'Tab') {
      e.preventDefault()
      if (e.key === 'Enter' && isImeConfirmingEnter(e)) return
      const chosen = popoverItems.value[activePopoverIndex.value]
      if (chosen) applyPopoverItem(chosen)
      return
    }
    if (e.key === 'Escape') {
      e.preventDefault()
      popoverDismissed.value = true
      return
    }
  }

  if (e.key === 'Enter' && !e.shiftKey) {
    e.preventDefault()
    if (isImeConfirmingEnter(e)) return
    void handleSend()
  }
}

function usePrompt(prompt: string): void {
  inputText.value = prompt
  nextTick(() => {
    autoResize()
    textareaRef.value?.focus()
  })
}

function onChipMouseMove(e: MouseEvent): void {
  const el = e.currentTarget as HTMLElement | null
  if (!el) return
  const rect = el.getBoundingClientRect()
  el.style.setProperty('--mx', `${e.clientX - rect.left}px`)
  el.style.setProperty('--my', `${e.clientY - rect.top}px`)
}

function handleMessageAreaClick(e: MouseEvent): void {
  const target = e.target as HTMLElement | null
  const btn = target?.closest<HTMLButtonElement>('button[data-copy-code]')
  if (btn) {
    const raw = decodeURIComponent(btn.dataset.copyCode || '')
    navigator.clipboard?.writeText(raw).then(() => {
      btn.textContent = '✓ 已复制'
      btn.classList.add('copied')
      window.setTimeout(() => {
        btn.textContent = '复制代码'
        btn.classList.remove('copied')
      }, 1500)
    }).catch(() => {})
    return
  }

  const anchor = target?.closest<HTMLAnchorElement>('a[href]')
  if (anchor && rpc.isWebView) {
    const href = anchor.getAttribute('href') || ''
    if (/^https?:\/\//i.test(href)) {
      e.preventDefault()
      void rpc.call('app.openExternal', { url: href }).catch(() => {})
    }
  }
}

function onMessageContextMenu(e: MouseEvent, msg: ChatMessage): void {
  e.preventDefault()
  e.stopPropagation()
  appStore.openContextMenu(e.clientX, e.clientY, [
    {
      id: 'copy-msg',
      label: '复制消息内容',
      action: () => {
        navigator.clipboard?.writeText(msg.content).then(() => {
          appStore.showToast('已复制到剪贴板')
        }).catch(() => {})
      },
    },
  ])
}

const isCurrentSessionTemporary = computed(() => {
  const sess = chatStore.activeSession
  if (sess?.sessionKind === 'temporary') return true
  if (sess && sess.workspaceId) return false
  return !workspaceStore.activeWorkspace
})

const currentWorkspaceBadgeLabel = computed(() => {
  if (isCurrentSessionTemporary.value) return '临时会话'
  const sessWsId = chatStore.activeSession?.workspaceId
  if (sessWsId) {
    const matched = workspaceStore.workspaces.find((w) => w.id === sessWsId)
    if (matched) return matched.name
  }
  return workspaceStore.activeWorkspace?.name || '临时会话'
})

async function handleSwitchToTemporaryMode(): Promise<void> {
  wsMenuOpen.value = false
  workspaceStore.clearActiveWorkspace?.(true)
  await chatStore.enterTemporarySessionMode()
}

async function handleSelectNewWorkspace(): Promise<void> {
  wsMenuOpen.value = false
  await workspaceStore.selectWorkspaceFolder()
}

watch(
  () => chatStore.activeSessionId,
  () => {
    cancelScrollChase()
    stickToBottom.value = true
    nextTick(() => scrollToLatest())
  },
)

watch(
  () => chatStore.isStreaming,
  (streaming) => {
    if (streaming) {
      stickToBottom.value = true
    }
  },
  { immediate: true },
)

let lastPlanSessionId: string | null = chatStore.activeSessionId
let lastPlanStepsCount = chatStore.activePlanSteps.length
let lastPlanCompleted = isPlanChecklistCompleted(chatStore.activePlanSteps)
let lastPlanStreaming = chatStore.isStreaming

watch(
  () => [
    chatStore.activeSessionId ?? '',
    chatStore.isStreaming ? 1 : 0,
    chatStore.activePlanSteps.map((s) => `${s.id}:${s.status}`).join(','),
  ].join('|'),
  () => {
    const sid = chatStore.activeSessionId
    const steps = chatStore.activePlanSteps
    const streaming = chatStore.isStreaming
    planExpanded.value = resolvePlanChecklistExpanded({
      currentExpanded: planExpanded.value,
      sessionChanged: sid !== lastPlanSessionId,
      steps,
      prevStepsCount: lastPlanStepsCount,
      prevCompleted: lastPlanCompleted,
      isStreaming: streaming,
      prevStreaming: lastPlanStreaming,
    })
    lastPlanSessionId = sid
    lastPlanStepsCount = steps.length
    lastPlanCompleted = isPlanChecklistCompleted(steps)
    lastPlanStreaming = streaming
  },
  { immediate: true },
)

watch(workspaceTab, (tab) => {
  if (tab === 'chat') {
    nextTick(() => scrollToLatest())
  }
})

watch(
  () => {
    const msgs = chatStore.activeMessages
    const last = msgs[msgs.length - 1]
    const traces = last?.toolTraces
    const subs = last?.subagents
    return [
      chatStore.activeSessionId ?? '',
      msgs.length,
      last?.id ?? '',
      last?.content.length ?? 0,
      last?.streaming ? 1 : 0,
      last?.error ?? '',
      last?.interrupted ? 1 : 0,
      last?.usageSummary?.stepCount ?? 0,
      last?.blocks
        ? last.blocks
            .map((b) => (b.kind === 'thinking' ? `${b.active ? 1 : 0}:${b.content.length}` : b.kind))
            .join(',')
        : '',
      traces ? traces.map((t) => `${t.status}:${t.output?.length ?? 0}`).join(',') : '',
      subs ? subs.map((s) => `${s.status}:${s.latestStep ?? ''}`).join(',') : '',
      chatStore.activePlanSteps.length,
      chatStore.activePlanReady ? 1 : 0,
    ].join('|')
  },
  () => {
    nextTick(() => {
      if (stickToBottom.value) {
        if (chatStore.isStreaming) {
          chaseScrollToBottom()
        } else {
          scrollToLatest()
        }
      }
    })
  },
)
</script>

<template>
  <main class="workspace" @click="closeAllComposerMenus">
    <!-- Main Pane Sub-header Bar (Antigravity-style: 对话/轨迹 on left, metrics + right panel toggle on right) -->
    <div class="ws-subtabs">
      <div v-if="chatStore.activeMessages.length > 0 || chatStore.activeUsageLogs.length > 0" class="subtab-seg">
        <button
          type="button"
          class="subtab-btn"
          :class="{ active: workspaceTab === 'chat' }"
          @click="workspaceTab = 'chat'"
        >
          <MessageSquare :size="13" />
          <span>对话</span>
        </button>
        <button
          type="button"
          class="subtab-btn"
          :class="{ active: workspaceTab === 'traces' }"
          @click="workspaceTab = 'traces'"
        >
          <Activity :size="13" />
          <span>轨迹</span>
          <span v-if="chatStore.activeUsageLogs.length > 0" class="subtab-badge">
            {{ chatStore.activeUsageLogs.length }}
          </span>
        </button>
      </div>
      <div v-else class="subtab-spacer" />

      <div class="subtab-right-actions">
        <div v-if="sessionTotals.steps > 0" class="subtab-summary" @click="workspaceTab = 'traces'">
          <Coins :size="12" />
          <span>
            {{ sessionTotals.steps }} 步 · {{ formatTokens(sessionTotals.prompt + sessionTotals.completion) }} tok ·
            {{ sessionTotals.credits }} 积分
          </span>
        </div>
        <button
          type="button"
          class="pane-toggle-btn"
          :class="{ active: !appStore.rightPanelCollapsed }"
          :title="appStore.rightPanelCollapsed ? '展开右侧工作区面板' : '收起右侧工作区面板'"
          @click="appStore.rightPanelCollapsed = !appStore.rightPanelCollapsed"
        >
          <PanelRight :size="15" />
        </button>
      </div>
    </div>

    <!-- Step & Token Waterfall Trace View -->
    <div v-if="workspaceTab === 'traces'" class="trace-waterfall-scroll">
      <div class="trace-kpi-grid">
        <div class="trace-kpi">
          <div class="kpi-label">推理步数</div>
          <div class="kpi-val">{{ sessionTotals.steps }} 步</div>
        </div>
        <div class="trace-kpi">
          <div class="kpi-label">Token 消耗（入 / 出 / 缓存）</div>
          <div class="kpi-val">
            {{ formatTokens(sessionTotals.prompt) }} / {{ formatTokens(sessionTotals.completion) }}
            <span class="kpi-sub">({{ formatTokens(sessionTotals.cached) }} 缓存)</span>
          </div>
        </div>
        <div class="trace-kpi">
          <div class="kpi-label">累计耗时</div>
          <div class="kpi-val">{{ (sessionTotals.durationMs / 1000).toFixed(2) }} s</div>
        </div>
        <div class="trace-kpi" title="与服务端网关 model_pricing_rules 计费规则与缓存折扣保持同步">
          <div class="kpi-label">本轮消耗积分</div>
          <div class="kpi-val accent">{{ sessionTotals.credits }} 积分</div>
        </div>
      </div>

      <div v-if="chatStore.activeUsageLogs.length === 0" class="trace-empty">
        当前对话暂无每步推理消耗记录，发送消息后将在此实时展示每步 Token、耗时与工具瀑布流。
      </div>

      <div v-else class="waterfall-list">
        <div v-for="step in chatStore.activeUsageLogs" :key="step.id" class="waterfall-card">
          <div class="wf-head">
            <span class="wf-step">{{ step.stepIndex === 0 ? '记忆提炼' : `Step #${step.stepIndex}` }}</span>
            <span class="wf-model">{{ step.modelId }}</span>
            <span class="wf-metrics">
              In {{ step.promptTokens.toLocaleString() }} · Out {{ step.completionTokens.toLocaleString() }}
              <template v-if="step.cachedTokens > 0"> · Cache {{ step.cachedTokens.toLocaleString() }}</template>
            </span>
            <span class="wf-right">
              <span>{{ step.durationMs }} ms</span>
              <span v-if="step.tokPerSec > 0">· {{ step.tokPerSec }} tok/s</span>
              <span class="wf-credits">· {{ step.estimatedCredits }} 积分</span>
            </span>
          </div>
          <div class="wf-bar-track">
            <div
              class="wf-bar-fill"
              :style="{ width: `${Math.max(4, Math.round((step.durationMs / maxStepDuration) * 100))}%` }"
            />
          </div>
          <div v-if="step.toolNames && step.toolNames.length > 0" class="wf-tools">
            <span v-for="(tn, idx) in step.toolNames" :key="`${step.id}-${idx}`" class="wf-tool-chip">
              {{ tn }}
            </span>
          </div>
        </div>
      </div>

      <div v-if="chatStore.activeTraces.length > 0" class="wf-traces-section">
        <div class="wf-section-title">工具执行与快照记录（{{ chatStore.activeTraces.length }}）</div>
        <ToolCallCard v-for="tr in chatStore.activeTraces" :key="tr.id" :trace="tr" />
      </div>
    </div>

    <!-- Message Stream or Welcome Screen -->
    <div
      v-else
      ref="scrollContainerRef"
      class="message-scroll"
      @click="handleMessageAreaClick"
      @wheel.passive="handleMessageWheel"
      @scroll.passive="handleMessageScroll"
    >
      <div v-if="chatStore.activeMessages.length === 0" class="welcome-wrap">
        <div class="welcome-badge">
          <BrandMark :size="24" variant="tile" />
        </div>
        <h1 class="welcome-title">你好，今天想推进什么工作？</h1>
        <p class="welcome-sub">
          你的本地智能办公与研发助手
        </p>
        <button type="button" class="welcome-ws-btn" @click="handleSelectNewWorkspace">
          <FolderOpen :size="14" />
          <span v-if="workspaceStore.activeWorkspace && !isCurrentSessionTemporary">
            当前工作区：{{ workspaceStore.activeWorkspace.name }}（点击切换，也可在下方切为临时会话）
          </span>
          <span v-else>当前为临时会话（无需强制选择工作区 · 点击可按需关联本地目录）</span>
        </button>
        <div class="prompt-grid">
          <button
            v-for="(p, idx) in quickPrompts"
            :key="p"
            type="button"
            class="prompt-chip"
            :style="{ '--stagger-i': idx }"
            @mousemove="onChipMouseMove"
            @click="usePrompt(p)"
          >
            <Zap :size="14" class="chip-icon" />
            <span>{{ p }}</span>
          </button>
        </div>
      </div>

      <div v-else class="messages-container">
        <div
          v-for="(msg, msgIdx) in chatStore.activeMessages"
          :key="msg.id"
          v-memo="[
            msg.id,
            getMessageStamp(msg),
            copiedMsgId === msg.id,
            msg.id === latestAssistantMessageId && !chatStore.isStreaming,
            expandedCodeVersion,
          ]"
          class="message-row"
          :class="[msg.role, { 'cv-deferred': !msg.streaming && msgIdx < chatStore.activeMessages.length - 6 }]"
          @contextmenu="onMessageContextMenu($event, msg)"
        >
          <div class="msg-avatar">
            <User v-if="msg.role === 'user'" :size="15" />
            <BrandMark v-else :size="20" variant="tile" />
          </div>
          <div class="msg-body">
            <template v-if="msg.role === 'user'">
              <div class="user-bubble selectable-text">
                <div v-if="msg.images && msg.images.length > 0" class="msg-images">
                  <img
                    v-for="(img, idx) in msg.images"
                    :key="`${msg.id}-img-${idx}`"
                    :src="img.dataUrl"
                    :alt="img.name"
                    class="msg-thumb"
                  />
                </div>
                <div v-if="msg.content">{{ msg.content }}</div>
              </div>
              <div v-if="msg.content" class="msg-action-bar user-actions">
                <button
                  type="button"
                  class="msg-action-btn"
                  :class="{ copied: copiedMsgId === msg.id }"
                  title="复制消息"
                  @click="copyMessageContent(msg)"
                >
                  <Check v-if="copiedMsgId === msg.id" :size="12" />
                  <Copy v-else :size="12" />
                  <span>{{ copiedMsgId === msg.id ? '已复制' : '复制' }}</span>
                </button>
                <button
                  type="button"
                  class="msg-action-btn"
                  title="填入输入框重新编辑"
                  @click="editUserMessageInComposer(msg)"
                >
                  <Pencil :size="12" />
                  <span>填入编辑</span>
                </button>
              </div>
            </template>

            <div v-else class="assistant-content">
              <!-- Chronological interleaved timeline: thinking <-> text <-> tool groups <-> subagents -->
              <template
                v-for="blk in getRenderedAssistantView(msg).blocks"
                :key="blk.id"
              >
                <ThinkingBlock
                  v-if="blk.kind === 'thinking' && blk.content"
                  :content="blk.content"
                  :active="blk.active"
                  :started-at="blk.startedAt"
                  :duration-ms="blk.durationMs"
                />

                <div
                  v-else-if="blk.kind === 'subagents' && blk.subagents.length > 0"
                  class="subagent-traces"
                >
                  <SubagentGroup :subagents="blk.subagents" />
                </div>

                <div
                  v-else-if="blk.kind === 'tools' && (getRenderedAssistantView(msg).toolItemsByBlockId[blk.id]?.length ?? 0) > 0"
                  class="tool-traces"
                >
                  <template
                    v-for="item in getRenderedAssistantView(msg).toolItemsByBlockId[blk.id]"
                    :key="item.id"
                  >
                    <ToolActivityGroup v-if="item.kind === 'explore_group'" :group="item" />
                    <ToolCallCard v-else :trace="item.trace" />
                  </template>
                </div>

                <div
                  v-else-if="
                    blk.kind === 'text' &&
                    (getRenderedAssistantView(msg).segmentsByBlockId[blk.id]?.length ?? 0) > 0
                  "
                  class="markdown-body turn-text-block"
                >
                  <div
                    v-for="seg in getRenderedAssistantView(msg).segmentsByBlockId[blk.id]"
                    :key="seg.key"
                    class="md-segment-wrap"
                    :class="{ 'is-code-collapsed': seg.isCodeBlock && seg.defaultCollapsed && !expandedCodeBlocks[`${blk.id}::${seg.key}`] }"
                  >
                    <div
                      class="md-segment"
                      :data-frozen="seg.frozen ? 'true' : 'false'"
                      v-html="seg.html"
                    />
                    <div
                      v-if="seg.isCodeBlock && seg.defaultCollapsed"
                      class="code-collapse-bar"
                      :class="{ expanded: Boolean(expandedCodeBlocks[`${blk.id}::${seg.key}`]) }"
                    >
                      <button
                        type="button"
                        class="code-collapse-btn"
                        @click="toggleCodeBlockExpand(`${blk.id}::${seg.key}`)"
                      >
                        {{ expandedCodeBlocks[`${blk.id}::${seg.key}`] ? '收起长代码' : `展开全部 ${seg.lineCount} 行代码` }}
                      </button>
                    </div>
                  </div>
                </div>
              </template>

              <div v-if="getRenderedAssistantView(msg).a2uiSurfaces.length > 0" class="a2ui-surfaces">
                <A2uiSurface
                  v-for="(surfacePayload, sIdx) in getRenderedAssistantView(msg).a2uiSurfaces"
                  :key="`${msg.id}-a2ui-${sIdx}`"
                  :payload="surfacePayload"
                />
              </div>

              <span v-if="getRenderedAssistantView(msg).isTailStreamingText" class="stream-cursor" />
              <div
                v-else-if="getRenderedAssistantView(msg).showAwaitingDots"
                class="typing-dots"
                role="status"
                aria-live="polite"
              >
                <div class="typing-status-left">
                  <span class="typing-pulse-dot" />
                  <em class="typing-label shimmer">{{ getThinkingStatusLabel(msg) }}</em>
                </div>
                <div class="typing-status-right">
                  <LiveTurnTimer
                    v-if="msg.streaming && typeof msg.turnStartedAt === 'number'"
                    :started-at="msg.turnStartedAt"
                  />
                  <ChevronRight :size="13" class="typing-chevron" />
                </div>
              </div>

              <div v-if="msg.error" class="error-banner">{{ msg.error }}</div>
              <div v-if="msg.interrupted" class="interrupted-banner">
                <span>流式输出中断（{{ msg.interruptReason || 'stream_interrupted' }}），已保留部分生成内容</span>
                <button
                  v-if="msg.canResume !== false && !chatStore.isStreaming"
                  type="button"
                  class="resume-btn"
                  @click="chatStore.resumeInterrupted()"
                >
                  断点继续
                </button>
              </div>

              <div v-if="!msg.streaming" class="assistant-footer-row">
                <button
                  v-if="msg.usageSummary && msg.usageSummary.stepCount > 0"
                  type="button"
                  class="usage-capsule"
                  title="点击查看每步 Token 与工具耗时轨迹"
                  @click="workspaceTab = 'traces'"
                >
                  <Coins :size="11" />
                  <span>
                    {{ msg.usageSummary.stepCount }} 步 ·
                    {{ formatTokens(msg.usageSummary.promptTokens + msg.usageSummary.completionTokens) }} tok ·
                    {{ msg.usageSummary.estimatedCredits }} 积分 ·
                    {{ (msg.usageSummary.totalDurationMs / 1000).toFixed(1) }}s
                  </span>
                </button>

                <div class="msg-action-bar">
                  <button
                    v-if="msg.content"
                    type="button"
                    class="msg-action-btn"
                    :class="{ copied: copiedMsgId === msg.id }"
                    title="复制回答全文"
                    @click="copyMessageContent(msg)"
                  >
                    <Check v-if="copiedMsgId === msg.id" :size="12" />
                    <Copy v-else :size="12" />
                    <span>{{ copiedMsgId === msg.id ? '已复制' : '复制' }}</span>
                  </button>
                  <button
                    v-if="isLatestAssistantMessage(msg) && !chatStore.isStreaming"
                    type="button"
                    class="msg-action-btn"
                    title="使用上一条提问重新生成"
                    @click="chatStore.regenerateLastTurn()"
                  >
                    <RotateCw :size="12" />
                    <span>重试</span>
                  </button>
                </div>
              </div>
            </div>
          </div>
        </div>

        <!-- Live Todo Checklist (chat.planUpdated) -->
        <div v-if="chatStore.activePlanSteps.length > 0" class="plan-checklist">
          <button type="button" class="plan-header" @click="planExpanded = !planExpanded">
            <ListTodo :size="13" class="chip-icon" />
            <span>任务清单</span>
            <span class="plan-progress">{{ chatStore.activePlanSteps.filter((s) => s.status === 'done').length }}/{{ chatStore.activePlanSteps.length }}</span>
            <span class="plan-header-spacer" />
            <ChevronDown v-if="planExpanded" :size="13" class="plan-chevron" />
            <ChevronRight v-else :size="13" class="plan-chevron" />
          </button>
          <div v-if="planExpanded" class="plan-steps">
            <div v-for="step in chatStore.activePlanSteps" :key="step.id" class="plan-step" :class="step.status">
              <CheckCircle2 v-if="step.status === 'done'" :size="14" class="step-icon done" />
              <span v-else-if="step.status === 'in_progress'" class="step-dots-spin" aria-hidden="true"><i /><i /><i /><i /></span>
              <XCircle v-else-if="step.status === 'failed'" :size="14" class="step-icon failed" />
              <AlertCircle v-else-if="step.status === 'blocked'" :size="14" class="step-icon blocked" />
              <MinusCircle v-else-if="step.status === 'skipped'" :size="14" class="step-icon skipped" />
              <Circle v-else :size="14" class="step-icon pending" />
              <span class="step-title">{{ step.title }}</span>
            </div>
          </div>
        </div>

        <!-- Plan Approval Card (plan.ready / chat.planReady) -->
        <Transition name="spring-pop">
          <div v-if="chatStore.activePlanReady" class="plan-approval liquid-glass">
            <div class="approval-title">计划已就绪，是否按此方案开始执行？</div>
            <p v-if="chatStore.activePlanReady.planSummary || chatStore.activePlanReady.summary" class="approval-sub">
              {{ chatStore.activePlanReady.planSummary || chatStore.activePlanReady.summary }}
            </p>
            <div class="approval-actions">
              <button type="button" class="approve-btn" @click="approvePlan(true)">批准并清空上下文执行</button>
              <button type="button" class="revise-btn" @click="approvePlan(false)">批准并继续执行</button>
              <button type="button" class="revise-btn" @click="revisePlan">提出修改意见</button>
            </div>
          </div>
        </Transition>
      </div>
    </div>

    <!-- Bottom Liquid Glass Composer -->
    <div class="composer-dock">
      <Transition name="jump-fade">
        <button
          v-if="!stickToBottom && workspaceTab === 'chat' && chatStore.activeMessages.length > 0 && !anyComposerOverlayOpen"
          type="button"
          class="jump-latest-btn"
          title="回到最新消息"
          @click.stop="scrollToLatest('smooth')"
        >
          <ArrowDown :size="13" />
          <span>回到最新</span>
        </button>
      </Transition>
      <div class="composer-inner">
        <Transition name="spring-pop">
          <div v-if="showCommandPopover" class="command-popover liquid-glass">
            <template v-for="(item, idx) in popoverItems" :key="item.key">
              <div
                v-if="item.group && (idx === 0 || popoverItems[idx - 1]?.group !== item.group)"
                class="command-group-header"
              >
                {{ item.group }}
              </div>
              <button
                type="button"
                class="command-item"
                :class="{ active: idx === activePopoverIndex }"
                @mouseenter="activePopoverIndex = idx"
                @click="applyPopoverItem(item)"
              >
                <MessageSquare
                  v-if="(item.kind === 'at-category' && item.icon === 'session') || item.kind === 'at-session'"
                  :size="13"
                  class="cmd-file-icon"
                />
                <User
                  v-else-if="(item.kind === 'at-category' && item.icon === 'expert') || item.kind === 'at-expert'"
                  :size="13"
                  class="cmd-file-icon"
                />
                <Zap
                  v-else-if="(item.kind === 'at-category' && item.icon === 'plugin') || item.kind === 'at-plugin'"
                  :size="13"
                  class="cmd-file-icon"
                />
                <FileText
                  v-else-if="item.kind === 'at' || (item.kind === 'at-category' && item.icon === 'file')"
                  :size="13"
                  class="cmd-file-icon"
                />
                <span class="command-cmd">{{ item.primary }}</span>
                <span class="command-label">{{ item.secondary }}</span>
                <ChevronRight v-if="item.kind === 'at-category'" :size="12" class="cmd-cat-arrow" />
              </button>
            </template>
          </div>
        </Transition>

        <div
          class="composer-box"
          :class="{ dragover: isDragOver }"
          @dragover.prevent="isDragOver = true"
          @dragleave="isDragOver = false"
          @drop.prevent="onDrop"
        >
        <!-- Antigravity-style Top Context Strip inside Composer (Workspace + Permission + Expert + Skill) -->
        <div class="composer-context-bar">
          <div class="model-picker" @click.stop>
            <button
              type="button"
              class="ctx-pill"
              :class="{ 'ws-active': !isCurrentSessionTemporary && Boolean(workspaceStore.activeWorkspace) }"
              :title="
                isCurrentSessionTemporary
                  ? '当前为临时会话（无需绑定本地目录），点击可按需切换或关联项目文件夹'
                  : workspaceStore.activeWorkspace?.path || '切换工作区或切回临时会话'
              "
              @click="toggleMenu('ws')"
            >
              <MessageSquare v-if="isCurrentSessionTemporary" :size="12" />
              <FolderOpen v-else :size="12" />
              <span class="ws-btn-label">{{ currentWorkspaceBadgeLabel }}</span>
              <ChevronDown :size="12" />
            </button>
            <Transition name="spring-pop">
              <div v-if="wsMenuOpen" class="model-dropdown ws-dropdown liquid-glass">
                <button
                  type="button"
                  class="perm-option"
                  :class="{ selected: isCurrentSessionTemporary }"
                  @click="handleSwitchToTemporaryMode"
                >
                  <span class="perm-title">临时会话（免选工作区）</span>
                  <span class="perm-desc">纯对话、联网查询与日常问答，不读取本地项目目录</span>
                </button>
                <div v-if="workspaceStore.workspaces.length > 0" class="ws-divider" />
                <button
                  v-for="ws in workspaceStore.workspaces"
                  :key="ws.id"
                  type="button"
                  class="perm-option"
                  :class="{ selected: !isCurrentSessionTemporary && ws.id === workspaceStore.activeWorkspace?.id }"
                  @click="
                    workspaceStore.switchWorkspace(ws.id);
                    wsMenuOpen = false;
                    if (appStore.rightPanelCollapsed) appStore.rightPanelCollapsed = false
                  "
                >
                  <span class="perm-title">{{ ws.name }}</span>
                  <span class="perm-desc">{{ ws.path }}</span>
                </button>
                <div class="ws-divider" />
                <button type="button" class="model-option ws-add-btn" @click="handleSelectNewWorkspace">
                  <FolderPlus :size="13" />
                  <span>打开本地文件夹…</span>
                </button>
              </div>
            </Transition>
          </div>

          <template v-if="showPermissionControl">
            <span class="ctx-sep" />

            <div class="model-picker" @click.stop>
              <button
                type="button"
                class="ctx-pill"
                title="本地操作审批权限：控制 AI 修改文件或运行命令时是否弹窗确认"
                @click="toggleMenu('perm')"
              >
                <Shield :size="12" />
                <span>{{ currentPermissionLabel }}</span>
                <ChevronDown :size="12" />
              </button>
              <Transition name="spring-pop">
                <div v-if="permMenuOpen" class="model-dropdown perm-dropdown liquid-glass">
                  <div class="model-group-caption">本地操作审批权限</div>
                  <button
                    v-for="opt in permissionOptions"
                    :key="opt.id"
                    type="button"
                    class="perm-option"
                    :class="{ selected: opt.id === chatStore.permissionMode }"
                    @click="
                      chatStore.permissionMode = opt.id;
                      permMenuOpen = false
                    "
                  >
                    <span class="perm-title">{{ opt.label }}</span>
                    <span class="perm-desc">{{ opt.desc }}</span>
                  </button>
                </div>
              </Transition>
            </div>
          </template>

          <span class="ctx-sep" />

          <!-- Expert Selector Dropdown -->
          <div class="model-picker" @click.stop>
            <button
              type="button"
              class="ctx-pill"
              :class="{ 'ws-active': Boolean(chatStore.selectedExpertId) }"
              title="选择对话专家人设（支持 108 位内置行业专家与自建专家）"
              @click="toggleExpertMenu"
            >
              <Sparkles :size="12" />
              <span class="ws-btn-label">{{ chatStore.selectedExpertName || '选择专家' }}</span>
              <ChevronDown :size="12" />
            </button>
            <Transition name="spring-pop">
              <div v-if="expertMenuOpen" class="model-dropdown expert-dropdown liquid-glass">
                <div class="dropdown-search-wrap">
                  <input
                    v-model="expertSearchQuery"
                    type="text"
                    class="dropdown-search-input"
                    placeholder="搜索 108+ 行业专家（如 架构 / Excel / 合同）…"
                    @click.stop
                  />
                </div>
                <button
                  type="button"
                  class="perm-option"
                  :class="{ selected: !chatStore.selectedExpertId }"
                  @click="selectComposerExpert(null, null)"
                >
                  <span class="perm-title">默认通用助手</span>
                  <span class="perm-desc">均衡覆盖办公文档与代码研发</span>
                </button>
                <div class="ws-divider" />
                <div class="dropdown-scroll-list">
                  <button
                    v-for="exp in filteredComposerExperts"
                    :key="exp.id"
                    type="button"
                    class="perm-option"
                    :class="{ selected: exp.id === chatStore.selectedExpertId }"
                    @click="selectComposerExpert(exp.id, exp.name)"
                  >
                    <span class="perm-title">{{ exp.name }} <em class="exp-cat-tag">{{ exp.category }}</em></span>
                    <span class="perm-desc">{{ exp.desc }}</span>
                  </button>
                  <div v-if="filteredComposerExperts.length === 0" class="dropdown-empty">未找到匹配专家</div>
                </div>
                <div class="ws-divider" />
                <button
                  type="button"
                  class="perm-option"
                  @click="
                    expertMenuOpen = false;
                    appStore.activeView = 'skills-experts'
                  "
                >
                  <span class="perm-title">+ 新建 / 管理专家与子Agent…</span>
                  <span class="perm-desc">自定义人设、限定目录与 Bash 命令权限</span>
                </button>
              </div>
            </Transition>
          </div>

          <!-- Skill Quick Picker moved to bottom-left ⚡ Rich Popover -->
        </div>

        <div v-if="appStore.modelDownloadProgress && appStore.modelDownloadProgress.stage !== 'ready'" class="model-dl-bar">
          <div class="dl-meta">
            <span>正在下载离线能力包 ({{ appStore.modelDownloadProgress.modelId }})</span>
            <span>{{ appStore.modelDownloadProgress.stage === 'extracting' ? '解压中…' : `${appStore.modelDownloadProgress.percent.toFixed(0)}%` }}</span>
          </div>
          <div class="dl-track">
            <div class="dl-fill" :style="{ width: `${appStore.modelDownloadProgress.percent}%` }" />
          </div>
        </div>

        <div v-if="voiceRecording || voicePartialText" class="voice-live-bar">
          <div class="wave-bars">
            <span v-for="(h, i) in waveBarHeights" :key="i" class="wave-bar" :style="{ height: `${h}px` }" />
          </div>
          <span class="voice-partial-text">
            {{ voicePartialText || '正在聆听…' }}
          </span>
          <label class="autosend-toggle" title="检测到句末停顿后自动发送消息">
            <input v-model="voiceAutoSend" type="checkbox" />
            <span>说完自动发送</span>
          </label>
        </div>

        <div v-if="chatStore.pendingContextReminders.length > 0" class="context-reminders-bar">
          <div
            v-for="(rem, idx) in chatStore.pendingContextReminders"
            :key="idx"
            class="context-reminder-chip"
            :title="rem"
          >
            <span>已附带 Diff 撤回上下文提示（&lt;context_reminder&gt;），发送消息时将自动同步给助手</span>
            <button
              type="button"
              class="reminder-dismiss-btn"
              title="移除此上下文提示"
              @click="chatStore.dismissContextReminder(idx)"
            >
              <X :size="11" />
            </button>
          </div>
        </div>

        <div v-if="pendingImages.length > 0" class="pending-images">
          <div v-for="(img, idx) in pendingImages" :key="`${img.name}-${idx}`" class="pending-thumb-wrap">
            <img :src="img.dataUrl" :alt="img.name" class="pending-thumb" />
            <button
              type="button"
              class="ocr-img-btn"
              :disabled="ocrLoading"
              title="本地离线 OCR 提取图片文字"
              @click="runOcrOnPendingImage(img)"
            >
              <ScanText :size="11" />
            </button>
            <button type="button" class="remove-img-btn" title="移除图片" @click="removeImage(idx)">
              <X :size="11" />
            </button>
          </div>
        </div>

        <label for="wf-composer-textarea" class="sr-only">对话消息输入框</label>
        <textarea
          id="wf-composer-textarea"
          ref="textareaRef"
          v-model="inputText"
          class="composer-input"
          rows="1"
          placeholder="输入消息，Enter 发送，Ctrl+V 粘贴截图，/ 调用指令，@ 引用文件…"
          @compositionend="onComposerCompositionEnd"
          @input="autoResize"
          @keydown="onKeyDown"
          @paste="onPaste"
        />
        <div class="composer-toolbar">
          <div class="toolbar-left">
            <!-- ⚡ Rich Categorized Quick Commands & Skills Popover -->
            <div class="model-picker" @click.stop>
              <button
                type="button"
                class="quick-bolt-btn"
                :class="{ active: skillMenuOpen }"
                title="快捷指令与技能"
                @click="toggleSkillMenu"
              >
                <Zap :size="14" />
              </button>
              <Transition name="spring-pop">
                <div v-if="skillMenuOpen" class="quick-cmd-popover liquid-glass" @click.stop>
                  <div class="qcp-header">
                    <div class="qcp-title-wrap">
                      <div class="qcp-title">快捷指令与技能</div>
                      <div class="qcp-sub">选一个 → 自动填进输入框；办公、研发与技能一键直达</div>
                    </div>
                    <div class="qcp-header-right">
                      <input
                        v-model="quickCmdSearch"
                        type="text"
                        class="qcp-search"
                        placeholder="搜索…"
                      />
                      <button type="button" class="qcp-close" @click="skillMenuOpen = false">
                        <X :size="14" />
                      </button>
                    </div>
                  </div>

                  <div class="qcp-cats">
                    <button
                      type="button"
                      class="qcp-cat-pill"
                      :class="{ active: quickCmdCat === 'office' }"
                      @click="selectQuickCmdCat('office')"
                    >
                      办公文档
                    </button>
                    <button
                      type="button"
                      class="qcp-cat-pill"
                      :class="{ active: quickCmdCat === 'dev' }"
                      @click="selectQuickCmdCat('dev')"
                    >
                      工程研发
                    </button>
                    <button
                      type="button"
                      class="qcp-cat-pill"
                      :class="{ active: quickCmdCat === 'skills' }"
                      @click="selectQuickCmdCat('skills')"
                    >
                      已装技能 ({{ extStore.skills.length }})
                    </button>
                    <button
                      v-if="pluginQuickCmdCount > 0"
                      type="button"
                      class="qcp-cat-pill"
                      :class="{ active: quickCmdCat === 'plugin' }"
                      @click="selectQuickCmdCat('plugin')"
                    >
                      能力套件 ({{ pluginQuickCmdCount }})
                    </button>
                  </div>

                  <div v-if="quickCmdSubTabs.length > 0 && !quickCmdSearch.trim()" class="qcp-subtabs">
                    <button
                      v-for="sub in quickCmdSubTabs"
                      :key="sub"
                      type="button"
                      class="qcp-sub-pill"
                      :class="{ active: quickCmdSub === sub }"
                      @click="quickCmdSub = sub"
                    >
                      <span v-if="quickCmdSub === sub" class="qcp-sub-dot" />
                      <span>{{ sub }}</span>
                    </button>
                  </div>

                  <div class="qcp-list">
                    <button
                      v-for="item in filteredQuickCmds"
                      :key="item.id"
                      type="button"
                      class="qcp-row"
                      @click="applyQuickCmd(item.prompt)"
                    >
                      <span class="qcp-row-dot" />
                      <span class="qcp-row-title">{{ item.title }}</span>
                      <span class="qcp-row-desc">{{ item.desc }}</span>
                      <span class="qcp-row-plus">+</span>
                    </button>
                    <div v-if="filteredQuickCmds.length === 0" class="dropdown-empty">
                      {{ quickCmdCat === 'skills' ? '暂未安装自定义技能，可前往技能市场一键安装' : '未找到匹配的快捷指令' }}
                    </div>
                  </div>
                </div>
              </Transition>
            </div>

            <div class="model-picker" @click.stop>
              <button
                type="button"
                class="model-btn"
                :title="authStore.autoModelMode !== false ? '已开启云端智能自动调度，点击可切换或手动指定模型' : '切换对话模型'"
                @click="toggleMenu('model')"
              >
                <Sparkles v-if="authStore.autoModelMode !== false" :size="12" class="auto-model-icon" />
                <span>{{ currentModelName }}</span>
                <ChevronDown :size="13" />
              </button>
              <Transition name="spring-pop">
                <div v-if="modelMenuOpen" class="model-dropdown model-catalog-dropdown liquid-glass">
                  <button
                    type="button"
                    class="perm-option model-auto-option"
                    :class="{ selected: authStore.autoModelMode !== false }"
                    @click="
                      authStore.enableAutoModel();
                      modelMenuOpen = false
                    "
                  >
                    <div class="model-opt-head">
                      <span class="perm-title">
                        <Sparkles :size="12" class="auto-model-icon" />
                        <span>智能自动（推荐）</span>
                      </span>
                      <Check v-if="authStore.autoModelMode !== false" :size="13" class="auto-model-icon" />
                    </div>
                    <span class="perm-desc">由官方云端自动匹配最优主力模型，省心免选</span>
                  </button>

                  <div class="ws-divider" />
                  <div class="model-group-caption" style="display: flex; align-items: center; justify-content: space-between;">
                    <span>手动指定模型</span>
                    <button
                      type="button"
                      class="model-refresh-btn"
                      title="立即从云端同步最新模型列表"
                      :disabled="modelsRefreshing"
                      style="display: inline-flex; align-items: center; gap: 4px; border: 0; background: transparent; color: var(--color-text-muted); font-size: 11px; cursor: pointer; padding: 2px 6px; border-radius: 4px;"
                      @click.stop="refreshModelsCatalog(false)"
                    >
                      <RotateCw :size="11" :class="{ spin: modelsRefreshing }" />
                      <span>{{ modelsRefreshing ? '同步中' : '刷新' }}</span>
                    </button>
                  </div>

                  <div class="dropdown-scroll-list">
                    <button
                      v-for="m in availableModels"
                      :key="m.id"
                      type="button"
                      class="model-option"
                      :class="{ selected: authStore.autoModelMode === false && m.id === authStore.selectedModelId }"
                      :disabled="m.accessible === false"
                      @click="
                        authStore.selectManualModel(m.id);
                        modelMenuOpen = false
                      "
                    >
                      <div class="model-opt-main">
                        <span class="model-opt-name">{{ formatModelDisplayName(m) }}</span>
                        <span class="model-cap-tag">{{ inferModelCapabilityTag(m) }}</span>
                      </div>
                      <div class="model-opt-right">
                        <span v-if="typeof m.creditMultiplier === 'number'" class="model-mult">
                          {{ m.creditMultiplier }}x
                        </span>
                        <Check
                          v-if="authStore.autoModelMode === false && m.id === authStore.selectedModelId"
                          :size="13"
                          class="auto-model-icon"
                        />
                      </div>
                    </button>
                  </div>
                </div>
              </Transition>
            </div>
          </div>

          <div class="toolbar-right">
            <!-- Compact Work Mode Dropdown -->
            <div class="model-picker" @click.stop>
              <button
                type="button"
                class="model-btn"
                title="对话模式：切换智能体工具 / 先规划后执行 / 轻量纯问答"
                @click="toggleMenu('workMode')"
              >
                <BrandMark v-if="chatStore.workMode === 'standard'" :size="14" variant="glyph" />
                <ListTodo v-else-if="chatStore.workMode === 'plan'" :size="13" />
                <MessageSquare v-else :size="13" />
                <span>{{ currentWorkModeLabel }}</span>
                <ChevronDown :size="13" />
              </button>
              <Transition name="spring-pop">
                <div v-if="workModeMenuOpen" class="model-dropdown perm-dropdown right-aligned liquid-glass">
                  <div class="model-group-caption">对话模式</div>
                  <button
                    v-for="wm in workModeOptions"
                    :key="wm.id"
                    type="button"
                    class="perm-option"
                    :class="{ selected: chatStore.workMode === wm.id }"
                    @click="
                      chatStore.workMode = wm.id;
                      workModeMenuOpen = false;
                      if (wm.id !== 'standard') permMenuOpen = false
                    "
                  >
                    <span class="perm-title">{{ wm.label }}</span>
                    <span class="perm-desc">{{ wm.desc }}</span>
                  </button>
                </div>
              </Transition>
            </div>

            <button
              type="button"
              class="mic-btn"
              :class="{ recording: voiceRecording, loading: voiceDownloading }"
              :disabled="voiceDownloading"
              :title="voiceRecording ? '停止语音输入' : '离线实时语音输入'"
              @click="toggleVoiceInput"
            >
              <Loader2 v-if="voiceDownloading" :size="14" class="spin" />
              <MicOff v-else-if="voiceRecording" :size="14" />
              <Mic v-else :size="14" />
            </button>

            <button
              type="button"
              class="send-btn"
              :class="{ abort: chatStore.isStreaming }"
              :disabled="!chatStore.isStreaming && !inputText.trim() && pendingImages.length === 0"
              :title="chatStore.isStreaming ? '停止生成' : '发送消息'"
              @click="handleSend"
            >
              <Square v-if="chatStore.isStreaming" :size="14" />
              <ArrowUp v-else :size="16" />
            </button>
          </div>
        </div>
        </div>
      </div>
    </div>
  </main>
</template>

<style scoped>
.workspace {
  flex: 1;
  min-width: 0;
  height: 100%;
  position: relative;
  display: flex;
  flex-direction: column;
  background: var(--bg-canvas);
  contain: layout style;
}

.sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

.message-scroll {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  overscroll-behavior: contain;
  padding: 24px 24px 28px;
}

.welcome-wrap {
  position: relative;
  max-width: 680px;
  margin: 10vh auto 0;
  text-align: center;
  display: flex;
  flex-direction: column;
  align-items: center;
}

.welcome-wrap::before {
  content: '';
  position: absolute;
  top: -40px;
  left: 50%;
  transform: translateX(-50%);
  width: 360px;
  height: 180px;
  border-radius: 50%;
  background: radial-gradient(circle, var(--accent-soft) 0%, transparent 70%);
  filter: blur(26px);
  pointer-events: none;
  z-index: 0;
}

.welcome-badge,
.welcome-title,
.welcome-sub,
.prompt-grid {
  position: relative;
  z-index: 1;
}

.welcome-badge {
  width: 44px;
  height: 44px;
  border-radius: 14px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  margin-bottom: 14px;
  animation: heroIn 380ms var(--ease-out-expo) both;
}

.welcome-title {
  margin: 0;
  font-size: 22px;
  font-weight: 600;
  letter-spacing: -0.02em;
  color: var(--text-primary);
}

@media (prefers-reduced-motion: no-preference) {
  .welcome-title {
    background: linear-gradient(105deg, var(--text-primary) 35%, var(--accent) 50%, var(--text-primary) 65%);
    background-size: 220% 100%;
    background-position: 100% 0;
    -webkit-background-clip: text;
    background-clip: text;
    color: transparent;
    animation: heroIn 380ms var(--ease-out-expo) both, titleShimmer 1.4s var(--ease-out-expo) 1 both;
  }
}

@keyframes titleShimmer {
  0%,
  100% {
    background-position: 100% 0;
  }
  50% {
    background-position: 0% 0;
  }
}

@keyframes heroIn {
  from {
    opacity: 0;
    transform: translateY(10px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.welcome-sub {
  margin: 8px 0 24px;
  font-size: 13px;
  color: var(--text-secondary);
}

.prompt-grid {
  display: flex;
  flex-wrap: wrap;
  justify-content: center;
  gap: 10px;
}

.prompt-chip {
  position: relative;
  overflow: hidden;
  display: inline-flex;
  align-items: center;
  gap: 7px;
  padding: 9px 14px;
  border-radius: 11px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-size: 12.5px;
  color: var(--text-secondary);
  animation: heroIn 360ms var(--ease-out-expo) calc(80ms + var(--stagger-i, 0) * 60ms) both;
  transition: background 0.15s ease, border-color 0.15s ease, color 0.15s ease, transform 0.16s var(--ease-out-expo);
}

.prompt-chip::after {
  content: '';
  position: absolute;
  inset: 0;
  background: radial-gradient(120px circle at var(--mx, 50%) var(--my, 50%), var(--accent-soft), transparent 70%);
  opacity: 0;
  transition: opacity 0.2s ease;
  pointer-events: none;
}

.prompt-chip:hover::after {
  opacity: 1;
}

.prompt-chip:hover {
  background: var(--bg-surface-hover);
  border-color: var(--border-strong);
  color: var(--text-primary);
  transform: translateY(-1px);
}

.chip-icon {
  color: var(--accent);
}

.messages-container {
  max-width: 820px;
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 18px;
}

.message-row {
  display: flex;
  gap: 12px;
  align-items: flex-start;
}

@media (prefers-reduced-motion: no-preference) {
  .message-row:not(.cv-deferred) {
    animation: msgEnter 180ms var(--ease-out-expo) both;
  }
}

.message-row.cv-deferred {
  content-visibility: auto;
  contain-intrinsic-size: auto none auto 132px;
}

@keyframes msgEnter {
  from {
    opacity: 0;
    transform: translateY(8px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.stream-cursor {
  display: inline-block;
  width: 7px;
  height: 7px;
  margin-top: 4px;
  border-radius: 50%;
  background: var(--accent);
  animation: streamPulse 1s ease-in-out infinite;
}

@keyframes streamPulse {
  0%,
  100% {
    opacity: 0.35;
    transform: scale(0.85);
  }
  50% {
    opacity: 1;
    transform: scale(1.15);
  }
}

.msg-avatar {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
}

.message-row.assistant .msg-avatar {
  background: var(--accent-soft);
  border-color: transparent;
  color: var(--accent);
}

.msg-body {
  flex: 1;
  min-width: 0;
}

.user-bubble {
  display: inline-block;
  padding: 9px 14px;
  border-radius: 12px;
  background: var(--bg-user-bubble);
  white-space: pre-wrap;
  line-height: 1.6;
}

.assistant-content {
  padding-top: 2px;
}

.turn-text-block + .tool-traces,
.turn-text-block + .subagent-traces,
.tool-traces + .turn-text-block,
.subagent-traces + .turn-text-block {
  margin-top: 8px;
}

.tool-traces {
  margin-bottom: 6px;
}

.md-segment-wrap {
  position: relative;
}

.md-segment-wrap.is-code-collapsed {
  max-height: 280px;
  overflow: hidden;
  border-radius: 11px;
}

.code-collapse-bar {
  position: absolute;
  left: 0;
  right: 0;
  bottom: 0;
  padding: 28px 12px 10px;
  display: flex;
  justify-content: center;
  background: linear-gradient(to bottom, transparent, var(--bg-code) 72%);
  pointer-events: none;
}

.code-collapse-bar.expanded {
  position: static;
  padding: 4px 0 8px;
  background: transparent;
}

.code-collapse-btn {
  pointer-events: auto;
  padding: 3px 11px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 500;
  background: var(--bg-surface);
  border: 1px solid var(--border-strong);
  color: var(--text-secondary);
  transition: color 0.14s ease, border-color 0.14s ease, background 0.14s ease;
}

.code-collapse-btn:hover {
  color: var(--accent);
  border-color: var(--accent);
  background: var(--accent-soft);
}

.assistant-footer-row {
  margin-top: 6px;
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.assistant-footer-row .usage-capsule {
  margin-top: 0;
}

.msg-action-bar {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  opacity: 0;
  transition: opacity 0.15s ease;
}

.user-actions {
  display: flex;
  margin-top: 4px;
}

.message-row:hover .msg-action-bar,
.message-row:focus-within .msg-action-bar {
  opacity: 1;
}

@media (hover: none) {
  .msg-action-bar {
    opacity: 1;
  }
}

.msg-action-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 8px;
  border-radius: 6px;
  font-size: 11.5px;
  color: var(--text-muted);
  transition: background 0.14s ease, color 0.14s ease;
}

.msg-action-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.msg-action-btn.copied {
  color: var(--accent);
}

.typing-dots {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  width: 100%;
  margin: 4px 0 6px;
  padding: 9px 14px;
  border-radius: 10px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
}

.typing-status-left {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1;
}

.typing-status-right {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.typing-chevron {
  color: var(--text-muted);
  flex-shrink: 0;
}

.typing-label {
  font-size: 12.5px;
  font-style: normal;
  color: var(--text-secondary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

@media (prefers-reduced-motion: no-preference) {
  .typing-label.shimmer {
    background: linear-gradient(
      90deg,
      var(--text-muted) 0%,
      var(--accent) 50%,
      var(--text-muted) 100%
    );
    background-size: 200% 100%;
    -webkit-background-clip: text;
    background-clip: text;
    -webkit-text-fill-color: transparent;
    animation: labelSweep 2.2s linear infinite;
  }
}

@keyframes labelSweep {
  from {
    background-position: 100% 0;
  }
  to {
    background-position: -100% 0;
  }
}

.typing-elapsed {
  margin-left: 4px;
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
}

.jump-latest-btn {
  position: absolute;
  left: 50%;
  bottom: calc(100% + 6px);
  transform: translateX(-50%);
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 12px;
  border-radius: 999px;
  font-size: 12px;
  color: var(--text-secondary);
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  box-shadow: 0 4px 14px rgba(0, 0, 0, 0.08);
  transition: color 0.14s ease, border-color 0.14s ease, background 0.14s ease;
}

.jump-latest-btn:hover {
  color: var(--accent);
  border-color: var(--accent);
  background: var(--accent-soft);
}

.jump-latest-btn:not(:disabled):active {
  transform: translateX(-50%) scale(0.97);
}

.jump-fade-enter-active,
.jump-fade-leave-active {
  transition: opacity 0.16s ease, transform 0.16s ease;
}

.jump-fade-leave-active {
  pointer-events: none;
}

.jump-fade-enter-from,
.jump-fade-leave-to {
  opacity: 0;
  transform: translate(-50%, 6px);
}

.typing-pulse-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--accent);
  flex-shrink: 0;
  animation: pulse 1.2s infinite ease-in-out;
}

@keyframes pulse {
  0%,
  80%,
  100% {
    opacity: 0.3;
    transform: scale(0.85);
  }
  40% {
    opacity: 1;
    transform: scale(1);
  }
}

.error-banner {
  margin-top: 8px;
  padding: 8px 12px;
  border-radius: 8px;
  background: var(--danger-soft);
  color: var(--danger);
  font-size: 12.5px;
}

.interrupted-banner {
  margin-top: 8px;
  padding: 8px 12px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  font-size: 12.5px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.resume-btn {
  padding: 4px 10px;
  border-radius: 6px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 12px;
  font-weight: 600;
  white-space: nowrap;
  cursor: pointer;
}

.resume-btn:hover {
  background: var(--accent-hover);
}

.composer-dock {
  flex-shrink: 0;
  position: relative;
  z-index: 20;
  padding: 8px 24px 16px;
  display: flex;
  flex-direction: column;
  align-items: center;
  background: var(--bg-canvas);
}

.composer-inner {
  position: relative;
  width: 100%;
  max-width: 780px;
}

.command-popover {
  position: absolute;
  left: 0;
  right: 0;
  bottom: calc(100% + 8px);
  width: 100%;
  padding: 6px;
  border-radius: 14px;
  transform-origin: bottom left;
  pointer-events: auto;
  display: flex;
  flex-direction: column;
  gap: 2px;
  max-height: 240px;
  overflow-y: auto;
  z-index: 30;
}

.command-item {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 7px 10px;
  border-radius: 9px;
  text-align: left;
  font-size: 12.5px;
  transition: background 0.14s ease;
}

.command-item:hover,
.command-item.active {
  background: var(--accent-soft);
}

.cmd-file-icon {
  color: var(--accent);
  flex-shrink: 0;
}

.command-group-header {
  padding: 6px 10px 3px;
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
  letter-spacing: 0.02em;
}

.cmd-cat-arrow {
  margin-left: auto;
  color: var(--text-muted);
  flex-shrink: 0;
}

.command-cmd {
  font-weight: 600;
  color: var(--accent);
  font-family: 'Cascadia Code', Consolas, monospace;
}

.command-label {
  color: var(--text-secondary);
  margin-left: auto;
  font-size: 11.5px;
}

.composer-box {
  width: 100%;
  max-width: 780px;
  border-radius: 18px;
  padding: 12px 14px 10px;
  pointer-events: auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  background: var(--bg-surface);
  border: 1px solid var(--border-strong);
  box-shadow:
    inset 0 1px 0 var(--glass-highlight),
    0 10px 30px -10px rgba(0, 0, 0, 0.12),
    0 2px 6px rgba(0, 0, 0, 0.04);
  transition: border-color 0.16s ease, box-shadow 0.16s ease;
}

.composer-box:focus-within {
  border-color: var(--accent-ring);
  box-shadow:
    inset 0 1px 0 var(--glass-highlight),
    0 0 0 3px var(--accent-soft),
    0 12px 32px -10px rgba(0, 0, 0, 0.16);
}

.composer-input {
  field-sizing: content;
  width: 100%;
  height: auto;
  min-block-size: 1.55lh;
  max-block-size: 168px;
  max-height: 168px;
  border: none;
  outline: none;
  resize: none;
  background: transparent;
  font-size: 14px;
  line-height: 1.55;
}

.composer-input::placeholder {
  color: var(--text-muted);
}

.composer-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.toolbar-left {
  display: flex;
  align-items: center;
  gap: 6px;
}

.model-picker {
  position: relative;
}

.model-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 10px;
  border-radius: 8px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
  background: var(--bg-surface-hover);
  transition: color 0.14s ease, background 0.14s ease;
}

.model-btn:hover {
  color: var(--text-primary);
}

.model-dropdown {
  position: absolute;
  left: 0;
  bottom: calc(100% + 8px);
  min-width: 210px;
  padding: 6px;
  border-radius: 12px;
  transform-origin: bottom left;
  display: flex;
  flex-direction: column;
  gap: 2px;
  z-index: 20;
}

.perm-dropdown {
  min-width: 240px;
}

.model-catalog-dropdown {
  min-width: 268px;
}

.auto-model-icon {
  color: var(--accent);
  flex-shrink: 0;
}

.model-opt-head {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.model-opt-head .perm-title {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}

.model-group-caption {
  padding: 4px 10px 2px;
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
}

.model-opt-main {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}

.model-opt-name {
  font-weight: 500;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.model-cap-tag {
  flex-shrink: 0;
  padding: 1px 6px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-muted);
  font-size: 10.5px;
}

.model-opt-right {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.model-mult {
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
}

.model-option,
.perm-option {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 7px 10px;
  border-radius: 8px;
  font-size: 12.5px;
  text-align: left;
  transition: background 0.14s ease;
}

.perm-option {
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;
}

.perm-title {
  font-weight: 600;
}

.perm-desc {
  font-size: 11px;
  color: var(--text-muted);
}

.model-option:hover:not(:disabled),
.perm-option:hover {
  background: var(--bg-surface-hover);
}

.model-option.selected,
.perm-option.selected {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.model-option:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}

.welcome-ws-btn {
  margin-bottom: 20px;
  display: inline-flex;
  align-items: center;
  gap: 8px;
  padding: 7px 14px;
  border-radius: 999px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
  font-size: 12.5px;
  transition: border-color var(--dur-micro) ease, color var(--dur-micro) ease, background var(--dur-micro) ease, transform var(--dur-micro) ease;
}

.welcome-ws-btn:hover {
  border-color: var(--accent-ring);
  color: var(--accent);
  background: var(--accent-soft);
}

.model-btn.ws-active {
  color: var(--accent);
}

.ws-btn-label {
  max-width: 140px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.ws-dropdown {
  min-width: 240px;
  max-width: 300px;
}

.ws-dropdown .perm-desc {
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.ws-divider {
  height: 1px;
  background: var(--border-subtle);
  margin: 4px 6px;
}

.ws-add-btn {
  justify-content: flex-start;
  gap: 7px;
  color: var(--accent);
  font-weight: 500;
}

.send-btn {
  width: 32px;
  height: 32px;
  border-radius: 10px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  background: var(--accent);
  color: var(--text-on-accent);
  transition: background 0.15s ease, opacity 0.15s ease, transform 0.15s ease;
}

.send-btn:hover:not(:disabled) {
  background: var(--accent-hover);
}

.send-btn:disabled {
  opacity: 0.38;
  cursor: default;
}

.send-btn.abort {
  background: var(--danger);
  color: #ffffff;
}

.workmode-seg {
  display: inline-flex;
  gap: 2px;
  padding: 2px;
  border-radius: 8px;
  background: var(--bg-surface-hover);
}

.wm-btn {
  padding: 3px 8px;
  border-radius: 6px;
  font-size: 11.5px;
  color: var(--text-secondary);
}

.wm-btn.active {
  background: var(--bg-surface);
  color: var(--accent);
  font-weight: 600;
}

.composer-box.dragover {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-ring), var(--glass-shadow);
}

.pending-images,
.msg-images {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-bottom: 6px;
}

.pending-thumb-wrap {
  position: relative;
  width: 54px;
  height: 54px;
  border-radius: 8px;
  overflow: hidden;
  border: 1px solid var(--border-subtle);
}

.pending-thumb,
.msg-thumb {
  width: 54px;
  height: 54px;
  object-fit: cover;
  border-radius: 8px;
}

.msg-thumb {
  width: 88px;
  height: 88px;
  border: 1px solid var(--border-subtle);
}

.remove-img-btn {
  position: absolute;
  top: 2px;
  right: 2px;
  width: 18px;
  height: 18px;
  border-radius: 50%;
  background: rgba(0, 0, 0, 0.65);
  color: #ffffff;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}

.plan-checklist {
  border-radius: 12px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  overflow: hidden;
  box-shadow: 0 1px 4px rgba(0, 0, 0, 0.04);
}

.plan-header {
  width: 100%;
  padding: 8px 14px;
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
  transition: background-color 140ms ease, color 140ms ease;
}

.plan-header:hover {
  background: var(--bg-hover);
  color: var(--text-primary);
}

.plan-progress {
  font-variant-numeric: tabular-nums;
  font-size: 11.5px;
  color: var(--text-muted);
}

.plan-header-spacer {
  flex: 1;
}

.plan-chevron {
  color: var(--text-muted);
}

.plan-steps {
  padding: 2px 14px 12px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.plan-step {
  display: flex;
  align-items: center;
  gap: 9px;
  font-size: 13px;
  line-height: 1.45;
  color: var(--text-secondary);
  transition: color 160ms ease;
}

.plan-step.in_progress {
  color: var(--text-primary);
  font-weight: 500;
}

.plan-step.done {
  color: var(--text-muted);
}

.plan-step.failed {
  color: var(--danger);
}

.plan-step.skipped {
  color: var(--text-muted);
}

.step-icon {
  flex-shrink: 0;
  color: var(--text-muted);
}

.step-icon.done {
  color: var(--text-muted);
  opacity: 0.78;
}

.step-icon.pending {
  opacity: 0.7;
}

.step-icon.blocked {
  color: var(--warning, #f59e0b);
}

.step-icon.failed {
  color: var(--danger);
}

.step-dots-spin {
  width: 14px;
  height: 14px;
  flex-shrink: 0;
  display: grid;
  grid-template-columns: repeat(2, 3.5px);
  grid-template-rows: repeat(2, 3.5px);
  gap: 2.5px;
  align-content: center;
  justify-content: center;
}

.step-dots-spin i {
  display: block;
  width: 3.5px;
  height: 3.5px;
  border-radius: 50%;
  background: var(--text-primary);
  animation: step-dot-pulse 1.1s ease-in-out infinite;
}

.step-dots-spin i:nth-child(2) {
  animation-delay: 0.18s;
}

.step-dots-spin i:nth-child(4) {
  animation-delay: 0.36s;
}

.step-dots-spin i:nth-child(3) {
  animation-delay: 0.54s;
}

@keyframes step-dot-pulse {
  0%, 100% {
    opacity: 0.25;
    transform: scale(0.8);
  }
  50% {
    opacity: 1;
    transform: scale(1.05);
  }
}

.plan-approval {
  border-radius: 14px;
  padding: 14px 16px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.approval-title {
  font-size: 13.5px;
  font-weight: 600;
}

.approval-sub {
  margin: 0;
  font-size: 12.5px;
  color: var(--text-secondary);
}

.approval-actions {
  display: flex;
  gap: 8px;
  margin-top: 2px;
}

.approve-btn {
  padding: 6px 14px;
  border-radius: 8px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 12.5px;
  font-weight: 600;
}

.approve-btn:hover {
  background: var(--accent-hover);
}

.revise-btn {
  padding: 6px 14px;
  border-radius: 8px;
  background: var(--bg-surface-hover);
  color: var(--text-primary);
  font-size: 12.5px;
  font-weight: 500;
}

.ws-subtabs {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 7px 20px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-canvas);
  flex-shrink: 0;
}

.subtab-seg {
  display: inline-flex;
  gap: 3px;
  padding: 2px;
  border-radius: 9px;
  background: var(--bg-surface-hover);
}

.subtab-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 10px;
  border-radius: 7px;
  font-size: 12px;
  color: var(--text-secondary);
}

.subtab-btn.active {
  background: var(--bg-surface);
  color: var(--text-primary);
  font-weight: 600;
}

.subtab-badge {
  padding: 0 5px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 10.5px;
  font-weight: 600;
}

.subtab-summary {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  font-size: 11.5px;
  color: var(--text-secondary);
  cursor: pointer;
}

.subtab-summary:hover {
  color: var(--accent);
}

.usage-capsule {
  margin-top: 8px;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 3px 10px;
  border-radius: 999px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-size: 11.5px;
  color: var(--text-secondary);
  transition: border-color 0.14s ease, color 0.14s ease;
}

.usage-capsule:hover {
  border-color: var(--accent);
  color: var(--accent);
}

.trace-waterfall-scroll {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 18px 24px 28px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.trace-kpi-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
  gap: 10px;
}

.trace-kpi {
  padding: 12px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.kpi-label {
  font-size: 11.5px;
  color: var(--text-muted);
}

.kpi-val {
  margin-top: 4px;
  font-size: 15px;
  font-weight: 600;
  color: var(--text-primary);
}

.kpi-val.accent {
  color: var(--accent);
}

.kpi-sub {
  font-size: 11.5px;
  font-weight: 400;
  color: var(--text-secondary);
}

.trace-empty {
  padding: 36px 20px;
  text-align: center;
  border-radius: 12px;
  border: 1px dashed var(--border-strong);
  color: var(--text-muted);
  font-size: 13px;
}

.waterfall-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.waterfall-card {
  padding: 11px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 7px;
}

.wf-head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  font-size: 12px;
}

.wf-step {
  padding: 2px 7px;
  border-radius: 6px;
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.wf-model {
  font-family: 'Cascadia Code', Consolas, monospace;
  color: var(--text-primary);
  font-weight: 500;
}

.wf-metrics {
  color: var(--text-secondary);
}

.wf-right {
  margin-left: auto;
  color: var(--text-secondary);
  display: inline-flex;
  gap: 4px;
}

.wf-credits {
  color: var(--accent);
  font-weight: 600;
}

.wf-bar-track {
  height: 5px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  overflow: hidden;
}

.wf-bar-fill {
  height: 100%;
  border-radius: 999px;
  background: var(--accent);
}

.wf-tools {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
}

.wf-tool-chip {
  padding: 2px 7px;
  border-radius: 6px;
  background: var(--bg-surface-hover);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11px;
  color: var(--text-secondary);
}

.wf-traces-section {
  margin-top: 6px;
}

.wf-section-title {
  font-size: 12.5px;
  font-weight: 600;
  color: var(--text-secondary);
  margin-bottom: 6px;
}

.toolbar-right {
  display: inline-flex;
  align-items: center;
  gap: 8px;
}

.mic-btn {
  width: 32px;
  height: 32px;
  border-radius: 10px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  border: 1px solid var(--border-subtle);
  transition: background 0.14s ease, color 0.14s ease, border-color 0.14s ease;
}

.mic-btn:hover:not(:disabled) {
  color: var(--accent);
  border-color: var(--accent);
}

.mic-btn.recording {
  background: var(--danger-soft);
  color: var(--danger);
  border-color: var(--danger);
}

.voice-live-bar {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 6px 10px;
  margin-bottom: 6px;
  border-radius: 10px;
  background: var(--accent-soft);
  font-size: 12px;
}

.wave-bars {
  display: flex;
  align-items: center;
  gap: 3px;
  height: 18px;
}

.wave-bar {
  width: 3px;
  border-radius: 999px;
  background: var(--accent);
  transition: height 0.08s ease;
}

.voice-partial-text {
  flex: 1;
  min-width: 0;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.autosend-toggle {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11.5px;
  color: var(--text-secondary);
  cursor: pointer;
  flex-shrink: 0;
}

.model-dl-bar {
  display: flex;
  flex-direction: column;
  gap: 5px;
  padding: 7px 10px;
  margin-bottom: 6px;
  border-radius: 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.dl-meta {
  display: flex;
  justify-content: space-between;
  font-size: 11.5px;
  color: var(--text-secondary);
}

.dl-track {
  height: 5px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  overflow: hidden;
}

.dl-fill {
  height: 100%;
  background: var(--accent);
  transition: width 0.15s ease;
}

.ocr-img-btn {
  position: absolute;
  left: -5px;
  bottom: -5px;
  width: 20px;
  height: 20px;
  border-radius: 999px;
  background: var(--accent);
  color: var(--text-on-accent);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  box-shadow: 0 2px 6px rgba(0, 0, 0, 0.25);
}

.ocr-img-btn:hover:not(:disabled) {
  background: var(--accent-hover);
}

.composer-context-bar {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 2px 2px 8px;
  margin-bottom: 6px;
  border-bottom: 1px solid var(--border-subtle);
}

.ctx-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 24px;
  padding: 0 8px;
  border-radius: 7px;
  font-size: 12px;
  color: var(--text-secondary);
  background: transparent;
  transition: background 0.15s ease, color 0.15s ease;
}

.ctx-pill:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.ctx-pill.ws-active {
  color: var(--accent);
  background: var(--accent-soft);
}

.ctx-sep {
  width: 1px;
  height: 12px;
  background: var(--border-subtle);
}

.subtab-spacer {
  flex: 1;
}

.subtab-right-actions {
  display: inline-flex;
  align-items: center;
  gap: 8px;
}

.pane-toggle-btn {
  width: 28px;
  height: 28px;
  border-radius: 7px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
  transition: background 0.15s ease, color 0.15s ease;
}

.pane-toggle-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.pane-toggle-btn.active {
  color: var(--accent);
  background: var(--accent-soft);
}

.expert-dropdown {
  width: 300px;
}

.dropdown-search-wrap {
  padding: 4px 4px 6px;
}

.dropdown-search-input {
  width: 100%;
  height: 30px;
  padding: 0 10px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12px;
  outline: none;
}

.dropdown-search-input:focus {
  border-color: var(--accent);
}

.dropdown-scroll-list {
  max-height: 240px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.exp-cat-tag {
  font-style: normal;
  font-size: 10px;
  padding: 1px 5px;
  margin-left: 4px;
  border-radius: 4px;
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 500;
}

.dropdown-empty {
  padding: 12px;
  text-align: center;
  font-size: 12px;
  color: var(--text-muted);
}

.model-dropdown.right-aligned {
  left: auto;
  right: 0;
  transform-origin: bottom right;
}

.quick-bolt-btn {
  width: 30px;
  height: 30px;
  border-radius: 999px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--accent);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  transition: all 0.16s ease;
}

.quick-bolt-btn:hover,
.quick-bolt-btn.active {
  background: var(--accent-soft);
  border-color: var(--accent);
}

.quick-cmd-popover {
  position: absolute;
  bottom: calc(100% + 10px);
  left: 0;
  width: 500px;
  max-width: calc(100vw - 320px);
  border-radius: 16px;
  padding: 14px 16px;
  transform-origin: bottom left;
  z-index: 60;
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.qcp-header {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  padding-bottom: 10px;
  border-bottom: 1px solid var(--border-subtle);
}

.qcp-title {
  font-size: 14px;
  font-weight: 700;
  color: var(--text-primary);
}

.qcp-sub {
  font-size: 11.5px;
  color: var(--text-muted);
  margin-top: 2px;
}

.qcp-header-right {
  display: flex;
  align-items: center;
  gap: 6px;
}

.qcp-search {
  width: 150px;
  height: 30px;
  padding: 0 12px;
  border-radius: 999px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12px;
  outline: none;
}

.qcp-search:focus {
  border-color: var(--accent);
}

.qcp-close {
  width: 26px;
  height: 26px;
  border-radius: 999px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
}

.qcp-close:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.qcp-cats {
  display: flex;
  align-items: center;
  gap: 6px;
}

.qcp-cat-pill {
  height: 28px;
  padding: 0 13px;
  border-radius: 999px;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-secondary);
  background: var(--bg-surface-hover);
  transition: all 0.16s ease;
}

.qcp-cat-pill.active {
  background: var(--text-primary);
  color: var(--bg-surface);
}

.qcp-subtabs {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}

.qcp-sub-pill {
  height: 26px;
  padding: 0 10px;
  border-radius: 7px;
  font-size: 12px;
  color: var(--text-secondary);
  background: transparent;
  border: 1px solid transparent;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  transition: all 0.15s ease;
}

.qcp-sub-pill:hover {
  background: var(--bg-surface-hover);
}

.qcp-sub-pill.active {
  background: var(--accent-soft);
  color: var(--accent);
  border-color: var(--accent-ring);
  font-weight: 600;
}

.qcp-sub-dot {
  width: 5px;
  height: 5px;
  border-radius: 999px;
  background: var(--accent);
}

.qcp-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
  max-height: 280px;
  overflow-y: auto;
  padding-right: 2px;
}

.qcp-row {
  display: flex;
  align-items: center;
  gap: 9px;
  padding: 10px 12px;
  border-radius: 10px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  text-align: left;
  transition: all 0.15s ease;
}

.qcp-row:hover {
  border-color: var(--accent);
  background: var(--bg-surface-hover);
}

.qcp-row-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
  background: var(--accent);
  flex-shrink: 0;
}

.qcp-row-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
}

.qcp-row-desc {
  flex: 1;
  min-width: 0;
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.qcp-row-plus {
  width: 22px;
  height: 22px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-size: 14px;
  flex-shrink: 0;
}

.qcp-row:hover .qcp-row-plus {
  background: var(--accent);
  color: var(--text-on-accent);
}

.context-reminders-bar {
  display: flex;
  flex-direction: column;
  gap: 4px;
  margin-bottom: 6px;
}

.context-reminder-chip {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 5px 10px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  border: 1px solid var(--accent-ring);
  font-size: 11.5px;
  font-weight: 500;
}

.reminder-dismiss-btn {
  width: 18px;
  height: 18px;
  border-radius: 999px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--accent);
  flex-shrink: 0;
}

.reminder-dismiss-btn:hover {
  background: var(--bg-surface-hover);
}
</style>
