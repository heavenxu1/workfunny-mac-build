import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import { rpc } from '@/bridge/rpc'
import type {
  AutomationOpenRunSessionPayload,
  BrowserHandoffRequestPayload,
  ChatCompactResult,
  ChatDeltaPayload,
  ChatDonePayload,
  ChatErrorPayload,
  ChatImageAttachment,
  ChatMessage,
  ChatPlanUpdatedPayload,
  ChatReasoningPayload,
  ChatSession,
  ChatStreamInterruptedPayload,
  HooksUntrustedDetectedPayload,
  PermissionMode,
  PlanReadyPayload,
  PlanStep,
  SandboxEgressBlockedPayload,
  SubagentCompletedPayload,
  SubagentStartedPayload,
  SubagentStepPayload,
  ToolConfirmRequestPayload,
  ToolProgressPayload,
  ToolResultPayload,
  ToolStartPayload,
  ToolTrace,
  TurnUsageLog,
  UserQuestionAnswerPayload,
  UserQuestionRequestPayload,
  WorkMode,
} from '@/bridge/types'
import { useAuthStore } from './auth'
import { useAppStore } from './app'
import { useExtensionsStore } from './extensions'
import { useWorkspaceStore } from './workspace'
import {
  clearSessionToolConfirms,
  dequeueToolConfirm,
  enqueueToolConfirm,
} from '@/utils/confirmQueue'
import { createFrameBatcher } from '@/utils/frameBatcher'
import { createAdaptiveStreamPacer } from '@/utils/streamPacer'
import {
  appendReasoningToTurn,
  appendSubagentToTurn,
  appendTextToTurn,
  appendToolTraceToTurn,
  finalizeActiveThinkingBlocks,
} from '@/utils/turnTimeline'

const PROGRESS_KEY_SEPARATOR = '\u0001'

export const useChatStore = defineStore('chat', () => {
  const sessions = ref<ChatSession[]>([])
  const activeSessionId = ref<string | null>(null)
  const messagesBySession = ref<Record<string, ChatMessage[]>>({})
  const isStreaming = ref(false)
  const streamingSessions = ref<Record<string, boolean>>({})
  const permissionMode = ref<PermissionMode>('default')
  const workMode = ref<WorkMode>('standard')
  const selectedExpertId = ref<string | null>(null)
  const selectedExpertName = ref<string | null>(null)
  const expertNameCache: Record<string, string> = {}

  function syncExpertStateFromSession(
    session: ChatSession | null | undefined,
    explicitName?: string | null,
  ): void {
    const nextId = session?.expertId?.trim() || null
    selectedExpertId.value = nextId
    if (!nextId) {
      selectedExpertName.value = null
      return
    }
    const extStore = useExtensionsStore()
    const trimmedExplicit = explicitName?.trim() || null
    const resolved = trimmedExplicit || expertNameCache[nextId] || extStore.resolveExpertName(nextId)
    if (resolved) {
      expertNameCache[nextId] = resolved
      selectedExpertName.value = resolved
      return
    }
    selectedExpertName.value = nextId
    void extStore.ensureExpertCatalogLoaded().then(() => {
      const loadedName = extStore.resolveExpertName(nextId)
      if (loadedName) {
        expertNameCache[nextId] = loadedName
        if (selectedExpertId.value === nextId) {
          selectedExpertName.value = loadedName
        }
      }
    })
  }

  function setSessionExpert(expertId: string | null, expertName?: string | null): void {
    const nextId = expertId?.trim() || null
    selectedExpertId.value = nextId
    if (!nextId) {
      selectedExpertName.value = null
    } else {
      const extStore = useExtensionsStore()
      const resolved = expertName?.trim() || expertNameCache[nextId] || extStore.resolveExpertName(nextId)
      if (resolved) {
        expertNameCache[nextId] = resolved
        selectedExpertName.value = resolved
      } else {
        selectedExpertName.value = nextId
        void extStore.ensureExpertCatalogLoaded().then(() => {
          const loadedName = extStore.resolveExpertName(nextId)
          if (loadedName) {
            expertNameCache[nextId] = loadedName
            if (selectedExpertId.value === nextId) {
              selectedExpertName.value = loadedName
            }
          }
        })
      }
    }

    const sid = activeSessionId.value
    if (sid) {
      const current = sessions.value.find((s) => s.id === sid)
      if (current && (current.expertId ?? null) !== nextId) {
        current.expertId = nextId
        sessions.value = [...sessions.value]
      }
    }
  }
  const planStepsBySession = ref<Record<string, PlanStep[]>>({})
  const planReadyBySession = ref<Record<string, PlanReadyPayload | null>>({})
  const usageLogsBySession = ref<Record<string, TurnUsageLog[]>>({})
  const tracesBySession = ref<Record<string, ToolTrace[]>>({})
  const confirmQueue = ref<ToolConfirmRequestPayload[]>([])
  const pendingConfirm = computed(() => confirmQueue.value[0] ?? null)
  const questionQueue = ref<UserQuestionRequestPayload[]>([])
  const pendingQuestion = computed(() => questionQueue.value[0] ?? null)
  const browserHandoffQueue = ref<BrowserHandoffRequestPayload[]>([])
  const pendingBrowserHandoff = computed(() => browserHandoffQueue.value[0] ?? null)
  const sandboxEgressQueue = ref<SandboxEgressBlockedPayload[]>([])
  const pendingSandboxEgress = computed(() => sandboxEgressQueue.value[0] ?? null)
  const untrustedHooksPrompt = ref<HooksUntrustedDetectedPayload | null>(null)
  const pendingContextReminders = ref<string[]>([])

  let initialized = false
  let msgSeq = 0

  function nextMessageId(prefix: string): string {
    msgSeq += 1
    return `${prefix}_${Date.now()}_${msgSeq}`
  }

  function settleInFlightMessageItems(
    msg: ChatMessage | undefined,
    terminalStatus: 'success' | 'error',
  ): void {
    if (!msg) return
    const now = Date.now()
    finalizeActiveThinkingBlocks(msg, now)
    if (msg.toolTraces) {
      for (const tr of msg.toolTraces) {
        if (tr.status === 'running') {
          tr.status = terminalStatus
          if (tr.durationMs === undefined && typeof tr.startedAt === 'number') {
            tr.durationMs = Math.max(0, now - tr.startedAt)
          }
        }
      }
    }
    if (msg.subagents) {
      for (const sub of msg.subagents) {
        if (sub.status === 'running') {
          sub.status = terminalStatus === 'success' ? 'completed' : 'error'
        }
      }
    }
  }

  const activeSession = computed(() =>
    sessions.value.find((s) => s.id === activeSessionId.value) ?? null,
  )

  const activeMessages = computed(() =>
    activeSessionId.value ? (messagesBySession.value[activeSessionId.value] ?? []) : [],
  )

  const activePlanSteps = computed(() =>
    activeSessionId.value ? (planStepsBySession.value[activeSessionId.value] ?? []) : [],
  )

  const activePlanReady = computed(() =>
    activeSessionId.value ? (planReadyBySession.value[activeSessionId.value] ?? null) : null,
  )

  const activeUsageLogs = computed(() =>
    activeSessionId.value ? (usageLogsBySession.value[activeSessionId.value] ?? []) : [],
  )

  const activeTraces = computed(() =>
    activeSessionId.value ? (tracesBySession.value[activeSessionId.value] ?? []) : [],
  )

  function clearSessionQueues(sid: string | null | undefined): void {
    if (!sid) return
    confirmQueue.value = clearSessionToolConfirms(confirmQueue.value, sid)
    questionQueue.value = questionQueue.value.filter((q) => q.sessionId !== sid)
    browserHandoffQueue.value = browserHandoffQueue.value.filter((h) => h.sessionId !== sid)
    sandboxEgressQueue.value = sandboxEgressQueue.value.filter((e) => e.sessionId !== sid)
  }

  function setSessionStreaming(sid: string | null | undefined, active: boolean): void {
    if (sid) {
      if (active) {
        streamingSessions.value = { ...streamingSessions.value, [sid]: true }
      } else if (streamingSessions.value[sid]) {
        const next = { ...streamingSessions.value }
        delete next[sid]
        streamingSessions.value = next
      }
    }
    if (!sid || sid === activeSessionId.value) {
      isStreaming.value = active
    }
  }

  function isSessionStreaming(sid: string): boolean {
    return Boolean(streamingSessions.value[sid]) || (sid === activeSessionId.value && isStreaming.value)
  }

  function ensureAssistantMessage(sid: string): ChatMessage {
    const list = messagesBySession.value[sid] ?? []
    const last = list[list.length - 1]
    if (last && last.role === 'assistant' && last.streaming) {
      return last
    }
    const created: ChatMessage = {
      id: nextMessageId('ast'),
      sessionId: sid,
      role: 'assistant',
      content: '',
      createdAt: new Date().toISOString(),
      streaming: true,
      toolTraces: [],
      blocks: [],
      turnStartedAt: Date.now(),
    }
    const nextList = [...list, created]
    messagesBySession.value[sid] = nextList
    const stored = messagesBySession.value[sid]
    return stored[stored.length - 1]
  }

  // Coarse multi-sentence chunks (e.g. Gemini streamGenerateContent) are smoothly paced across
  // animation frames while fine-grained token streams pass through on the next frame.
  // Every non-delta lifecycle event or user action flushes buffers synchronously to preserve strict ordering.
  const reasoningPacer = createAdaptiveStreamPacer((sid, text) => {
    setSessionStreaming(sid, true)
    const msg = ensureAssistantMessage(sid)
    appendReasoningToTurn(msg, text)
    messagesBySession.value[sid] = [...(messagesBySession.value[sid] ?? [])]
  })

  const deltaPacer = createAdaptiveStreamPacer((sid, text) => {
    setSessionStreaming(sid, true)
    const msg = ensureAssistantMessage(sid)
    appendTextToTurn(msg, text)
    messagesBySession.value[sid] = [...(messagesBySession.value[sid] ?? [])]
  })

  const progressBatcher = createFrameBatcher((key, text) => {
    const sepIndex = key.indexOf(PROGRESS_KEY_SEPARATOR)
    if (sepIndex < 0) return
    const sid = key.slice(0, sepIndex)
    const cid = key.slice(sepIndex + PROGRESS_KEY_SEPARATOR.length)
    const list = messagesBySession.value[sid] ?? []
    const last = [...list].reverse().find((m) => m.role === 'assistant')
    if (!last?.toolTraces) return
    const trace = last.toolTraces.find((t) => t.callId === cid || t.id === cid)
    if (trace) {
      trace.output = (trace.output || '') + text
      messagesBySession.value[sid] = [...list]
    }
  })

  function flushStreamBuffers(): void {
    reasoningPacer.flushAll()
    deltaPacer.flushAll()
    progressBatcher.flushAll()
  }

  function flushSessionStreamBuffers(sid: string | null | undefined): void {
    if (!sid) {
      flushStreamBuffers()
      return
    }
    reasoningPacer.flushKey(sid)
    deltaPacer.flushKey(sid)
  }

  function onTimelineEvent<T extends { sessionId?: string }>(
    event: string,
    handler: (payload: T) => void | Promise<void>,
  ): void {
    rpc.on(event, (payload: T) => {
      const sid = payload?.sessionId || activeSessionId.value
      flushSessionStreamBuffers(sid)
      void handler(payload)
    })
  }

  function init(): void {
    if (initialized) return
    initialized = true

    rpc.on('chat.reasoning', (payload: ChatReasoningPayload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      const chunk = payload.text ?? payload.delta ?? payload.reasoning ?? ''
      if (!chunk) return
      // Finish any queued text from an earlier step/turn before starting a new thinking block
      deltaPacer.flushKey(sid)
      reasoningPacer.push(sid, chunk)
    })

    rpc.on('chat.delta', (payload: ChatDeltaPayload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      // Finish any queued reasoning characters for this session before visible answer text starts
      reasoningPacer.flushKey(sid)
      const chunk = payload.text ?? payload.delta ?? payload.content ?? ''
      if (!chunk) {
        // Preserve legacy behaviour: an empty delta still materialises the streaming assistant message
        // without flushing queued text deltas in deltaPacer.
        ensureAssistantMessage(sid)
        messagesBySession.value[sid] = [...(messagesBySession.value[sid] ?? [])]
        return
      }
      deltaPacer.push(sid, chunk)
    })

    onTimelineEvent<ToolStartPayload & { toolCallId?: string; argumentsJson?: string }>('tool.start', (payload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      setSessionStreaming(sid, true)
      const cid = payload.toolCallId || payload.callId || `tc_${Date.now()}_${Math.random().toString(36).slice(2, 6)}`
      const msg = ensureAssistantMessage(sid)
      appendToolTraceToTurn(msg, {
        id: cid,
        callId: cid,
        toolName: payload.toolName,
        status: 'running',
        arguments: payload.argumentsJson ?? payload.arguments,
        startedAt: Date.now(),
      })
      messagesBySession.value[sid] = [...(messagesBySession.value[sid] ?? [])]
    })

    rpc.on('tool.progress', (payload: ToolProgressPayload & { toolCallId?: string; outputChunk?: string }) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      const cid = payload.toolCallId || payload.callId
      const chunk = payload.outputChunk ?? payload.output
      if (!cid || !chunk) return
      progressBatcher.push(`${sid}${PROGRESS_KEY_SEPARATOR}${cid}`, chunk)
    })

    rpc.on('tool.result', (payload: ToolResultPayload & { toolCallId?: string; resultJson?: string }) => {
      progressBatcher.flushAll()
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      const cid = payload.toolCallId || payload.callId
      const list = messagesBySession.value[sid] ?? []
      const last = [...list].reverse().find((m) => m.role === 'assistant')
      if (!last?.toolTraces) return
      const trace = cid
        ? last.toolTraces.find((t) => t.callId === cid || t.id === cid)
        : last.toolTraces.find((t) => t.status === 'running')
      if (trace) {
        const rawStatus = (payload.status || '').toLowerCase()
        trace.status =
          rawStatus === 'completed' || rawStatus === 'success'
            ? 'success'
            : rawStatus === 'denied'
              ? 'denied'
              : rawStatus === 'error' || rawStatus === 'aborted' || payload.ok === false
                ? 'error'
                : 'success'

        if (payload.output !== undefined) {
          trace.output = payload.output
        } else if (payload.resultJson) {
          try {
            const parsed = JSON.parse(payload.resultJson) as { output?: string; diff?: string }
            trace.output = parsed.output ?? payload.resultJson
            if (parsed.diff && !trace.diff) trace.diff = parsed.diff
          } catch {
            trace.output = payload.resultJson
          }
        }
        if (payload.diff !== undefined) trace.diff = payload.diff
        if (payload.durationMs !== undefined) {
          trace.durationMs = payload.durationMs
        } else if (trace.durationMs === undefined && typeof trace.startedAt === 'number') {
          trace.durationMs = Math.max(0, Date.now() - trace.startedAt)
        }
        if (payload.snapshotId !== undefined) trace.snapshotId = payload.snapshotId
        messagesBySession.value[sid] = [...list]
      }
    })

    rpc.on('tool.confirmRequest', (payload: ToolConfirmRequestPayload) => {
      confirmQueue.value = enqueueToolConfirm(confirmQueue.value, payload)
    })

    rpc.on('chat.userQuestionRequest', (payload: UserQuestionRequestPayload) => {
      if (!payload?.requestId) return
      if (!questionQueue.value.some((q) => q.requestId === payload.requestId)) {
        questionQueue.value = [...questionQueue.value, payload]
      }
    })

    rpc.on('browser.handoffRequested', (payload: BrowserHandoffRequestPayload) => {
      if (!payload?.requestId) return
      if (!browserHandoffQueue.value.some((h) => h.requestId === payload.requestId)) {
        browserHandoffQueue.value = [...browserHandoffQueue.value, payload]
      }
    })

    rpc.on('sandbox.egressBlocked', (payload: SandboxEgressBlockedPayload) => {
      if (!payload?.host) return
      const sid = payload.sessionId || activeSessionId.value || 'default'
      const normalized: SandboxEgressBlockedPayload = { ...payload, sessionId: sid }
      const exists = sandboxEgressQueue.value.some(
        (e) =>
          e.sessionId === normalized.sessionId &&
          e.host.toLowerCase() === normalized.host.toLowerCase() &&
          e.port === normalized.port,
      )
      if (!exists) {
        sandboxEgressQueue.value = [...sandboxEgressQueue.value, normalized]
      }
    })

    rpc.on('chat.planUpdated', (payload: ChatPlanUpdatedPayload) => {
      const sid = payload?.sessionId || activeSessionId.value
      if (!sid || !Array.isArray(payload?.steps)) return
      planStepsBySession.value = {
        ...planStepsBySession.value,
        [sid]: payload.steps,
      }
    })

    const handlePlanReady = (payload: PlanReadyPayload): void => {
      const sid = payload?.sessionId || activeSessionId.value
      if (!sid) return
      if (Array.isArray(payload?.steps) && payload.steps.length > 0) {
        planStepsBySession.value = {
          ...planStepsBySession.value,
          [sid]: payload.steps,
        }
      }
      planReadyBySession.value = {
        ...planReadyBySession.value,
        [sid]: payload,
      }
    }

    rpc.on('plan.ready', handlePlanReady)
    rpc.on('chat.planReady', handlePlanReady)

    rpc.on('automation.openRunSession', async (payload: AutomationOpenRunSessionPayload) => {
      if (!payload?.sessionId) return
      useAppStore().activeView = 'chat'
      await loadSessions()
      await selectSession(payload.sessionId, true)
    })

    onTimelineEvent<SubagentStartedPayload>('subagent.started', (payload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      setSessionStreaming(sid, true)
      const msg = ensureAssistantMessage(sid)
      appendSubagentToTurn(msg, {
        id: payload.subagentId,
        role: payload.role,
        task: payload.task,
        status: 'running',
        modelId: payload.modelId,
        preset: payload.preset,
      })
      messagesBySession.value[sid] = [...(messagesBySession.value[sid] ?? [])]
    })

    rpc.on('subagent.step', (payload: SubagentStepPayload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      const list = messagesBySession.value[sid] ?? []
      const last = [...list].reverse().find((m) => m.role === 'assistant')
      const sub = last?.subagents?.find((s) => s.id === payload.subagentId)
      if (sub) {
        sub.latestStep = payload.stepSummary || payload.step || payload.message || ''
        messagesBySession.value[sid] = [...list]
      }
    })

    rpc.on('subagent.completed', (payload: SubagentCompletedPayload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (!sid) return
      const list = messagesBySession.value[sid] ?? []
      const last = [...list].reverse().find((m) => m.role === 'assistant')
      const sub = last?.subagents?.find((s) => s.id === payload.subagentId)
      if (sub) {
        const failed = payload.ok === false || payload.status === 'error'
        sub.status = failed ? 'error' : 'completed'
        if (payload.result !== undefined) sub.result = payload.result
        if (payload.durationMs !== undefined) sub.durationMs = payload.durationMs
        if (payload.modelId !== undefined) sub.modelId = payload.modelId
        if (payload.preset !== undefined) sub.preset = payload.preset
        if (payload.usageSummary?.estimatedCredits !== undefined) {
          sub.estimatedCredits = payload.usageSummary.estimatedCredits
        }
        if (payload.usageSummary?.promptTokens !== undefined) {
          sub.promptTokens = payload.usageSummary.promptTokens
        }
        if (payload.usageSummary?.completionTokens !== undefined) {
          sub.completionTokens = payload.usageSummary.completionTokens
        }
        if (payload.usageSummary?.cachedTokens !== undefined) {
          sub.cachedTokens = payload.usageSummary.cachedTokens
        }
        messagesBySession.value[sid] = [...list]
      }
    })

    // Telemetry & sidebar metadata events must NEVER flush deltaPacer: AgentLoop emits
    // chat.stepUsage right before chat.done, and SseChatService emits chat.sessionRenamed
    // right after chat.done — flushing here would snap-dump the entire buffered answer.
    rpc.on('chat.stepUsage', (payload: TurnUsageLog) => {
      const sid = payload?.sessionId || activeSessionId.value
      if (!sid) return
      const existing = usageLogsBySession.value[sid] ?? []
      usageLogsBySession.value = {
        ...usageLogsBySession.value,
        [sid]: [...existing, payload],
      }
    })

    rpc.on('chat.sessionRenamed', (payload: { sessionId?: string; title?: string }) => {
      const sid = payload?.sessionId
      const nextTitle = payload?.title?.trim()
      if (!sid || !nextTitle) return
      const target = sessions.value.find((s) => s.id === sid)
      if (target) {
        target.title = nextTitle
        target.updatedAt = new Date().toISOString()
      }
    })

    rpc.on('chat.done', (payload: ChatDonePayload) => {
      const sid = payload.sessionId || activeSessionId.value
      if (sid) {
        reasoningPacer.flushKey(sid)
      } else {
        reasoningPacer.flushAll()
      }
      progressBatcher.flushAll()

      const finalizeTurn = (): void => {
        setSessionStreaming(sid, false)
        if (!sid) return
        clearSessionQueues(sid)
        const list = messagesBySession.value[sid] ?? []
        const last = list[list.length - 1]
        if (last && last.role === 'assistant') {
          last.streaming = false
          settleInFlightMessageItems(last, 'success')
          if (payload.content && !last.content) {
            appendTextToTurn(last, payload.content)
          }
          if (payload.usageSummary) {
            last.usageSummary = payload.usageSummary
          }
          messagesBySession.value[sid] = [...list]
        }
        void loadSessionTelemetry(sid)
      }

      if (sid) {
        deltaPacer.drainAndRun(sid, finalizeTurn)
      } else {
        finalizeTurn()
      }
    })

    onTimelineEvent<ChatErrorPayload>('chat.error', (payload) => {
      const sid = payload.sessionId || activeSessionId.value
      setSessionStreaming(sid, false)
      if (!sid) return
      clearSessionQueues(sid)
      const list = messagesBySession.value[sid] ?? []
      const last = list[list.length - 1]
      if (last && last.role === 'assistant' && last.streaming) {
        last.streaming = false
        settleInFlightMessageItems(last, 'error')
        last.error = payload.message || '请求失败'
      } else {
        list.push({
          id: nextMessageId('err'),
          sessionId: sid,
          role: 'assistant',
          content: '',
          createdAt: new Date().toISOString(),
          error: payload.message || '请求失败',
        })
      }
      messagesBySession.value[sid] = [...list]
    })

    onTimelineEvent<ChatStreamInterruptedPayload>('chat.streamInterrupted', (payload) => {
      const sid = payload.sessionId || activeSessionId.value
      setSessionStreaming(sid, false)
      if (!sid) return
      clearSessionQueues(sid)
      const list = messagesBySession.value[sid] ?? []
      const last = list[list.length - 1]
      if (last && last.role === 'assistant') {
        last.streaming = false
        settleInFlightMessageItems(last, 'error')
        last.interrupted = true
        last.interruptReason = payload.reason || 'stream_interrupted'
        last.canResume = payload.canResume ?? true
      } else {
        list.push({
          id: payload.messageId || nextMessageId('int'),
          sessionId: sid,
          role: 'assistant',
          content: '',
          createdAt: new Date().toISOString(),
          streaming: false,
          interrupted: true,
          interruptReason: payload.reason || 'stream_interrupted',
          canResume: payload.canResume ?? true,
        })
      }
      messagesBySession.value[sid] = [...list]
      void loadSessionTelemetry(sid)
    })

    rpc.on('hooks.untrustedDetected', (payload: HooksUntrustedDetectedPayload) => {
      if (payload && payload.hooksFilePath && payload.sha256Hash) {
        untrustedHooksPrompt.value = payload
      }
    })
  }

  async function trustWorkspaceHooks(): Promise<void> {
    const prompt = untrustedHooksPrompt.value
    if (!prompt?.hooksFilePath || !prompt.sha256Hash) return
    await rpc.call('hooks.trustWorkspace', {
      workspacePath: prompt.workspacePath,
      hooksFilePath: prompt.hooksFilePath,
      sha256Hash: prompt.sha256Hash,
    })
    untrustedHooksPrompt.value = null
    useAppStore().showToast('已授信当前工作区 Hooks 配置')
  }

  function dismissUntrustedHooks(): void {
    untrustedHooksPrompt.value = null
  }

  async function respondToolConfirm(
    approved: boolean,
    options?: { scope?: string; selectedRule?: string; denyFeedback?: string },
  ): Promise<void> {
    const { head, rest } = dequeueToolConfirm(confirmQueue.value)
    if (!head) return
    confirmQueue.value = rest
    await rpc.call('tool.confirm', {
      requestId: head.requestId,
      approved,
      scope: options?.scope ?? 'once',
      selectedRule: options?.selectedRule ?? null,
      denyFeedback: options?.denyFeedback ?? null,
    }).catch(() => {})
  }

  async function compactSession(reason = 'manual'): Promise<ChatCompactResult | null> {
    flushStreamBuffers()
    if (!activeSessionId.value) return null
    const res = await rpc.call<ChatCompactResult>('chat.compact', {
      sessionId: activeSessionId.value,
      reason,
    })
    return res
  }

  async function approvePlan(clearContext = false): Promise<void> {
    flushStreamBuffers()
    const sid = activeSessionId.value
    if (!sid) return
    const pending = planReadyBySession.value[sid]
    if (pending?.planId) {
      await rpc.call('plan.approve', {
        sessionId: sid,
        planId: pending.planId,
        clearContext,
      }).catch(() => {})
    }
    dismissPlanReady()
    workMode.value = 'standard'
    await sendMessage('已批准计划，请开始按步骤执行。')
  }

  async function rejectPlan(feedback = ''): Promise<void> {
    flushStreamBuffers()
    const sid = activeSessionId.value
    if (!sid) return
    const pending = planReadyBySession.value[sid]
    if (pending?.planId) {
      await rpc.call('plan.reject', {
        sessionId: sid,
        planId: pending.planId,
        feedback,
      }).catch(() => {})
    }
    dismissPlanReady()
  }

  async function loadSessions(): Promise<void> {
    init()
    try {
      const res = await rpc.call<{ sessions?: ChatSession[] } | ChatSession[]>('chat.listSessions')
      const list = Array.isArray(res) ? res : (res?.sessions ?? [])
      sessions.value = list
      if (list.length > 0 && !activeSessionId.value) {
        await selectSession(list[0].id)
      }
    } catch {
      // Keep local empty state
    }
  }

  async function loadSessionTelemetry(sessionId: string): Promise<void> {
    try {
      const [logs, traces] = await Promise.all([
        rpc.call<TurnUsageLog[]>('chat.getUsageLogs', { sessionId }).catch(() => [] as TurnUsageLog[]),
        rpc.call<Array<{ id: string; toolCallId?: string; toolName: string; status: string; argumentsJson?: string; resultJson?: string; durationMs?: number; snapshotId?: string }>>('chat.getTraces', { sessionId }).catch(() => []),
      ])
      if (Array.isArray(logs)) {
        usageLogsBySession.value = { ...usageLogsBySession.value, [sessionId]: logs }
      }
      if (Array.isArray(traces)) {
        const mapped: ToolTrace[] = traces.map((t) => {
          let output: string | undefined
          let diff: string | undefined
          let snapId = t.snapshotId
          if (t.resultJson) {
            try {
              const parsed = JSON.parse(t.resultJson) as { output?: string; diff?: string; snapshotId?: string }
              output = parsed.output
              diff = parsed.diff
              snapId = snapId || parsed.snapshotId
            } catch {
              output = t.resultJson
            }
          }
          return {
            id: t.id,
            callId: t.toolCallId,
            toolName: t.toolName,
            status: t.status === 'completed' ? 'success' : (t.status as ToolTrace['status']),
            arguments: t.argumentsJson,
            output,
            diff,
            durationMs: t.durationMs,
            snapshotId: snapId,
          }
        })
        tracesBySession.value = { ...tracesBySession.value, [sessionId]: mapped }
      }
    } catch {
      // Non-fatal
    }
  }

  function markSnapshotUndone(snapshotId: string | null | undefined): void {
    if (!snapshotId) return
    for (const sid of Object.keys(messagesBySession.value)) {
      const list = messagesBySession.value[sid]
      if (!list) continue
      let touched = false
      for (const m of list) {
        for (const tr of m.toolTraces ?? []) {
          if (tr.snapshotId === snapshotId && !tr.undone) {
            tr.undone = true
            touched = true
          }
        }
      }
      if (touched) {
        messagesBySession.value[sid] = [...list]
      }
    }
    for (const sid of Object.keys(tracesBySession.value)) {
      for (const tr of tracesBySession.value[sid] ?? []) {
        if (tr.snapshotId === snapshotId) {
          tr.undone = true
        }
      }
    }
  }

  async function undoSnapshot(trace: ToolTrace): Promise<void> {
    if (!trace.snapshotId || trace.undone) return
    try {
      const res = await rpc.call<{ restored: boolean; message?: string }>('fs.undoSnapshot', {
        snapshotId: trace.snapshotId,
      })
      if (res?.restored) {
        trace.undone = true
        markSnapshotUndone(trace.snapshotId)
      }
      useAppStore().showToast(res?.message || (res?.restored ? '已撤销本次修改' : '快照无法撤销'))
      await useWorkspaceStore().refreshAll()
    } catch (err) {
      useAppStore().showToast(err instanceof Error ? err.message : '撤销修改失败')
    }
  }

  function normalizeHistoryMessages(
    rawMessages: Array<ChatMessage & { toolCallsJson?: string; toolCallId?: string }>,
    sessionTraces: ToolTrace[],
  ): ChatMessage[] {
    const traceByCallId = new Map<string, ToolTrace>()
    for (const tr of sessionTraces) {
      const key = tr.callId || tr.id
      if (key) traceByCallId.set(key, tr)
    }

    const result: ChatMessage[] = []
    let currentAssistant: ChatMessage | null = null

    for (const raw of rawMessages) {
      const role = (raw.role || '').toLowerCase()
      if (role === 'system') continue

      if (role === 'user') {
        currentAssistant = null
        result.push({
          ...raw,
          role: 'user',
          streaming: false,
        })
        continue
      }

      if (role === 'tool') {
        // Attach tool result to current assistant's collapsible toolTraces if not already present;
        // NEVER render raw tool output (e.g. [dir] / 1: # ...) as a standalone chat bubble!
        if (raw.toolCallId) {
          const existingTrace = traceByCallId.get(raw.toolCallId)
          if (existingTrace) {
            if (!currentAssistant) {
              currentAssistant = {
                id: `ast_hist_${raw.id}`,
                sessionId: raw.sessionId,
                role: 'assistant',
                content: '',
                createdAt: raw.createdAt,
                streaming: false,
                toolTraces: [],
                blocks: [],
              }
              result.push(currentAssistant)
            }
            appendToolTraceToTurn(currentAssistant, existingTrace)
          }
        }
        continue
      }

      if (role === 'assistant') {
        const matchedTraces: ToolTrace[] = []
        if (raw.toolCallsJson) {
          try {
            const calls = JSON.parse(raw.toolCallsJson) as Array<{ id?: string; function?: { name?: string; arguments?: string } }>
            for (const c of calls) {
              if (c.id && traceByCallId.has(c.id)) {
                matchedTraces.push(traceByCallId.get(c.id)!)
              }
            }
          } catch {
            // ignore malformed json
          }
        }

        const trimmed = (raw.content || '').trim()
        const hasTurnMeta = Boolean(raw.usageSummary || raw.error || raw.interrupted || (raw.a2uiSurfaces && raw.a2uiSurfaces.length > 0))
        if (!trimmed && matchedTraces.length === 0 && !hasTurnMeta) {
          // Skip completely empty assistant shell rows (prevents blank robot avatars)
          continue
        }

        if (!currentAssistant) {
          currentAssistant = {
            ...raw,
            role: 'assistant',
            content: '',
            streaming: false,
            toolTraces: [],
            blocks: [],
          }
          result.push(currentAssistant)
        } else {
          if (raw.usageSummary) currentAssistant.usageSummary = raw.usageSummary
          if (raw.error) currentAssistant.error = raw.error
          if (raw.interrupted) {
            currentAssistant.interrupted = true
            if (raw.interruptReason) currentAssistant.interruptReason = raw.interruptReason
            if (raw.canResume !== undefined) currentAssistant.canResume = raw.canResume
          }
          if (Array.isArray(raw.a2uiSurfaces) && raw.a2uiSurfaces.length > 0) {
            currentAssistant.a2uiSurfaces = [...(currentAssistant.a2uiSurfaces ?? []), ...raw.a2uiSurfaces]
          }
        }
        if (trimmed) {
          appendTextToTurn(currentAssistant, trimmed)
        }
        for (const tr of matchedTraces) {
          appendToolTraceToTurn(currentAssistant, tr)
        }
      }
    }

    return result
  }

  function hasActiveInMemoryStream(sessionId: string): boolean {
    if (!streamingSessions.value[sessionId]) return false
    const existing = messagesBySession.value[sessionId]
    return Boolean(existing && existing.some((m) => m.streaming))
  }

  let selectSessionSeq = 0

  async function selectSession(sessionId: string, forceReload = false): Promise<void> {
    const seq = ++selectSessionSeq
    flushStreamBuffers()
    activeSessionId.value = sessionId
    isStreaming.value = Boolean(streamingSessions.value[sessionId])
    syncExpertStateFromSession(sessions.value.find((s) => s.id === sessionId))
    if (hasActiveInMemoryStream(sessionId)) {
      void loadSessionTelemetry(sessionId)
      return
    }

    const hasCachedMessages = Boolean(messagesBySession.value[sessionId])
    if (!forceReload && hasCachedMessages) {
      if (!tracesBySession.value[sessionId] || !usageLogsBySession.value[sessionId]) {
        void loadSessionTelemetry(sessionId)
      }
      return
    }

    const [, rawMessages] = await Promise.all([
      loadSessionTelemetry(sessionId),
      (async (): Promise<ChatMessage[] | null> => {
        try {
          const res = await rpc.call<{ messages?: ChatMessage[]; expertId?: string | null } | ChatMessage[]>('chat.getSession', { sessionId })
          if (res && !Array.isArray(res) && 'expertId' in res) {
            const target = sessions.value.find((s) => s.id === sessionId)
            const remoteExpertId = res.expertId?.trim() || null
            if (target && (target.expertId ?? null) !== remoteExpertId) {
              target.expertId = remoteExpertId
              sessions.value = [...sessions.value]
            }
            if (seq === selectSessionSeq && activeSessionId.value === sessionId) {
              syncExpertStateFromSession(target ?? ({ expertId: remoteExpertId } as ChatSession))
            }
          }
          return Array.isArray(res) ? res : (res?.messages ?? [])
        } catch {
          try {
            const res = await rpc.call<{ messages?: ChatMessage[] } | ChatMessage[]>('chat.getMessages', { sessionId })
            return Array.isArray(res) ? res : (res?.messages ?? [])
          } catch {
            return null
          }
        }
      })(),
    ])

    if (hasActiveInMemoryStream(sessionId)) return
    if (rawMessages !== null) {
      messagesBySession.value[sessionId] = normalizeHistoryMessages(rawMessages, tracesBySession.value[sessionId] ?? [])
    } else if (!messagesBySession.value[sessionId]) {
      messagesBySession.value[sessionId] = []
    }
    if (seq === selectSessionSeq && activeSessionId.value === sessionId) {
      isStreaming.value = Boolean(streamingSessions.value[sessionId])
    }
  }

  async function createSession(
    title = '新对话',
    expertId?: string,
    options?: { workspaceId?: string | null; temporary?: boolean; expertName?: string | null },
  ): Promise<ChatSession> {
    flushStreamBuffers()
    const authStore = useAuthStore()
    const workspaceStore = useWorkspaceStore()
    const resolvedExpertId = expertId?.trim() || null
    const explicitWorkspaceId =
      options && 'workspaceId' in options
        ? (options.workspaceId ?? null)
        : (workspaceStore.activeWorkspace?.id ?? null)
    const isTemporary =
      options?.temporary !== undefined ? Boolean(options.temporary) : !explicitWorkspaceId
    const targetWorkspaceId = isTemporary ? null : explicitWorkspaceId
    try {
      const created = await rpc.call<ChatSession>('chat.createSession', {
        title,
        modelId: authStore.selectedModelId,
        workspaceId: targetWorkspaceId,
        expertId: resolvedExpertId ?? undefined,
        workMode: workMode.value,
        temporary: isTemporary,
      })
      const session: ChatSession = created?.id
        ? { ...created, expertId: created.expertId ?? resolvedExpertId }
        : {
            id: `local_${Date.now()}`,
            title,
            modelId: authStore.selectedModelId,
            workspaceId: targetWorkspaceId,
            expertId: resolvedExpertId,
            workMode: workMode.value,
            sessionKind: isTemporary ? 'temporary' : 'chat',
            updatedAt: new Date().toISOString(),
          }
      sessions.value = [session, ...sessions.value]
      messagesBySession.value[session.id] = []
      activeSessionId.value = session.id
      isStreaming.value = false
      syncExpertStateFromSession(session, options?.expertName)
      return session
    } catch {
      const fallback: ChatSession = {
        id: `local_${Date.now()}`,
        title,
        modelId: authStore.selectedModelId,
        workspaceId: targetWorkspaceId,
        expertId: resolvedExpertId,
        workMode: workMode.value,
        sessionKind: isTemporary ? 'temporary' : 'chat',
        updatedAt: new Date().toISOString(),
      }
      sessions.value = [fallback, ...sessions.value]
      messagesBySession.value[fallback.id] = []
      activeSessionId.value = fallback.id
      isStreaming.value = false
      syncExpertStateFromSession(fallback, options?.expertName)
      return fallback
    }
  }

  function bindActiveSessionWorkspace(workspaceId: string | null): void {
    const sid = activeSessionId.value
    if (!sid) return
    const current = sessions.value.find((s) => s.id === sid)
    if (!current) return
    if ((messagesBySession.value[sid]?.length ?? 0) === 0) {
      if (workspaceId) {
        current.workspaceId = workspaceId
        current.sessionKind = 'chat'
      } else {
        current.workspaceId = null
        current.sessionKind = 'temporary'
      }
      sessions.value = [...sessions.value]
    }
  }

  async function enterTemporarySessionMode(): Promise<void> {
    const sid = activeSessionId.value
    if (sid) {
      const current = sessions.value.find((s) => s.id === sid)
      if (current && (messagesBySession.value[sid]?.length ?? 0) === 0) {
        current.workspaceId = null
        current.sessionKind = 'temporary'
        sessions.value = [...sessions.value]
        return
      }
      if (current && (current.sessionKind === 'temporary' || !current.workspaceId)) {
        return
      }
    }
    await createSession('新对话', undefined, { temporary: true })
  }

  async function renameSession(sessionId: string, nextTitle: string): Promise<boolean> {
    const trimmed = nextTitle.trim().slice(0, 80)
    if (!sessionId || !trimmed) return false
    const target = sessions.value.find((s) => s.id === sessionId)
    const prevTitle = target?.title
    if (target) {
      if (target.title === trimmed) return true
      target.title = trimmed
      target.updatedAt = new Date().toISOString()
      sessions.value = [...sessions.value]
    }
    try {
      await rpc.call('chat.renameSession', { sessionId, title: trimmed })
      return true
    } catch (err) {
      if (target && prevTitle !== undefined) {
        target.title = prevTitle
        sessions.value = [...sessions.value]
      }
      useAppStore().showToast(err instanceof Error ? err.message : '重命名对话失败')
      return false
    }
  }

  async function deleteSession(sessionId: string): Promise<void> {
    flushStreamBuffers()
    clearSessionQueues(sessionId)
    setSessionStreaming(sessionId, false)
    sessions.value = sessions.value.filter((s) => s.id !== sessionId)
    delete messagesBySession.value[sessionId]
    if (activeSessionId.value === sessionId) {
      const nextSession = sessions.value[0] ?? null
      const nextId = nextSession?.id ?? null
      activeSessionId.value = nextId
      isStreaming.value = nextId ? Boolean(streamingSessions.value[nextId]) : false
      syncExpertStateFromSession(nextSession)
    }
    try {
      await rpc.call('chat.deleteSession', { sessionId })
    } catch {
      // Ignore backend cleanup failure
    }
  }

  async function sendMessage(rawContent: string, images: ChatImageAttachment[] = []): Promise<void> {
    const content = rawContent.trim()
    if ((!content && images.length === 0) || isStreaming.value) return
    flushStreamBuffers()

    const authStore = useAuthStore()
    const appStore = useAppStore()
    const workspaceStore = useWorkspaceStore()
    if (!authStore.isAuthenticated) {
      appStore.authModalOpen = true
      appStore.showToast('请先登录 WorkFunny 账号以使用云端模型')
      return
    }

    init()
    const pendingExpertId = selectedExpertId.value
    const pendingExpertName = selectedExpertName.value
    let sid = activeSessionId.value
    if (!sid) {
      const created = await createSession(
        (content || images[0]?.name || '图片对话').slice(0, 24),
        pendingExpertId ?? undefined,
        { expertName: pendingExpertName },
      )
      sid = created.id
    } else {
      const current = sessions.value.find((s) => s.id === sid)
      if (current && (current.title === '新对话' || current.title === '欢迎使用 WorkFunny Desktop')) {
        current.title = (content || images[0]?.name || '新对话').slice(0, 24)
        current.updatedAt = new Date().toISOString()
      }
    }

    const currentSession = sessions.value.find((s) => s.id === sid)
    if (currentSession && (currentSession.expertId ?? null) !== (selectedExpertId.value ?? null)) {
      currentSession.expertId = selectedExpertId.value ?? null
    }
    const isTemporarySession =
      currentSession?.sessionKind === 'temporary' ||
      (!currentSession?.workspaceId && !workspaceStore.activeWorkspace?.id)
    if (
      !isTemporarySession &&
      currentSession &&
      !currentSession.workspaceId &&
      (messagesBySession.value[sid]?.length ?? 0) === 0 &&
      workspaceStore.activeWorkspace?.id
    ) {
      currentSession.workspaceId = workspaceStore.activeWorkspace.id
      currentSession.sessionKind = 'chat'
    }
    const effectiveWorkspaceId = isTemporarySession
      ? undefined
      : (currentSession?.workspaceId ?? workspaceStore.activeWorkspace?.id ?? undefined)

    if (!planReadyBySession.value[sid] && workMode.value !== 'plan' && (planStepsBySession.value[sid]?.length ?? 0) > 0) {
      planStepsBySession.value = {
        ...planStepsBySession.value,
        [sid]: [],
      }
    }

    if (planReadyBySession.value[sid]) {
      planReadyBySession.value = { ...planReadyBySession.value, [sid]: null }
    }

    const list = messagesBySession.value[sid] ?? []
    list.push({
      id: nextMessageId('usr'),
      sessionId: sid,
      role: 'user',
      content,
      images: images.length > 0 ? images : undefined,
      createdAt: new Date().toISOString(),
    })
    list.push({
      id: nextMessageId('ast'),
      sessionId: sid,
      role: 'assistant',
      content: '',
      createdAt: new Date().toISOString(),
      streaming: true,
      toolTraces: [],
      blocks: [],
      turnStartedAt: Date.now(),
    })
    messagesBySession.value[sid] = [...list]
    setSessionStreaming(sid, true)

    const reminders = pendingContextReminders.value.splice(0, pendingContextReminders.value.length)
    const dispatchContent =
      reminders.length > 0
        ? [content, ...reminders].filter(Boolean).join('\n\n')
        : content

    try {
      await rpc.call('chat.send', {
        sessionId: sid,
        modelId: authStore.selectedModelId,
        content: dispatchContent,
        permissionMode: permissionMode.value,
        workMode: workMode.value,
        workspaceId: effectiveWorkspaceId,
        temporary: isTemporarySession,
        expertId: selectedExpertId.value ?? '',
        images: images.length > 0 ? images : undefined,
      })
    } catch (err) {
      setSessionStreaming(sid, false)
      const msgList = messagesBySession.value[sid] ?? []
      const last = msgList[msgList.length - 1]
      if (last && last.role === 'assistant') {
        last.streaming = false
        settleInFlightMessageItems(last, 'error')
        last.error = err instanceof Error ? err.message : '发送失败'
        messagesBySession.value[sid] = [...msgList]
      }
    }
  }

  async function abort(): Promise<void> {
    if (!isStreaming.value) return
    flushStreamBuffers()
    const sid = activeSessionId.value
    clearSessionQueues(sid)
    try {
      await rpc.call('chat.abort', { sessionId: sid })
    } finally {
      flushStreamBuffers()
      setSessionStreaming(sid, false)
      if (sid) {
        clearSessionQueues(sid)
        const list = messagesBySession.value[sid] ?? []
        const last = list[list.length - 1]
        if (last && last.role === 'assistant' && last.streaming) {
          last.streaming = false
          settleInFlightMessageItems(last, 'error')
          if (!last.content) {
            appendTextToTurn(last, '（已停止生成）')
          }
          messagesBySession.value[sid] = [...list]
        }
      }
    }
  }

  async function regenerateLastTurn(): Promise<void> {
    flushStreamBuffers()
    const sid = activeSessionId.value
    if (!sid || isStreaming.value) return
    const list = messagesBySession.value[sid] ?? []
    for (let i = list.length - 1; i >= 0; i -= 1) {
      const m = list[i]
      if (m.role === 'user' && (m.content.trim() || (m.images && m.images.length > 0))) {
        await sendMessage(m.content, m.images ? [...m.images] : [])
        return
      }
    }
  }

  function dismissPlanReady(): void {
    if (!activeSessionId.value) return
    planReadyBySession.value = {
      ...planReadyBySession.value,
      [activeSessionId.value]: null,
    }
  }

  async function resumeInterrupted(): Promise<void> {
    flushStreamBuffers()
    if (isStreaming.value || !activeSessionId.value) return
    const list = messagesBySession.value[activeSessionId.value] ?? []
    for (let i = list.length - 1; i >= 0; i--) {
      if (list[i].role === 'assistant' && list[i].interrupted) {
        list[i].interrupted = false
        break
      }
    }
    messagesBySession.value[activeSessionId.value] = [...list]
    await sendMessage('请从上次流式中断处继续输出，不要重复已经生成的内容。')
  }

  async function submitUserQuestionAnswer(payload: UserQuestionAnswerPayload): Promise<void> {
    try {
      await rpc.call('chat.answerQuestion', payload)
    } finally {
      questionQueue.value = questionQueue.value.filter((q) => q.requestId !== payload.requestId)
    }
  }

  async function completeBrowserHandoff(requestId: string, completed: boolean, userNote?: string): Promise<void> {
    try {
      await rpc.call('browser.completeHandoff', { requestId, completed, userNote: userNote || null })
    } finally {
      browserHandoffQueue.value = browserHandoffQueue.value.filter((h) => h.requestId !== requestId)
    }
  }

  async function approveSandboxEgressDomain(host: string, sessionId?: string): Promise<void> {
    const sid = sessionId || activeSessionId.value || null
    try {
      await rpc.call('sandbox.approveEgressDomain', { host, sessionId: sid })
    } finally {
      const targetHost = host.toLowerCase()
      sandboxEgressQueue.value = sandboxEgressQueue.value.filter(
        (e) => !((!sid || e.sessionId === sid) && e.host.toLowerCase() === targetHost),
      )
    }
  }

  function dismissSandboxEgressAlert(host: string, port?: number, sessionId?: string): void {
    const targetHost = host.toLowerCase()
    sandboxEgressQueue.value = sandboxEgressQueue.value.filter(
      (e) =>
        !(
          (!sessionId || e.sessionId === sessionId) &&
          e.host.toLowerCase() === targetHost &&
          (port === undefined || e.port === port)
        ),
    )
  }

  function queueContextReminder(reminder: string): void {
    const trimmed = reminder.trim()
    if (!trimmed) return
    if (!pendingContextReminders.value.includes(trimmed)) {
      pendingContextReminders.value = [...pendingContextReminders.value, trimmed]
    }
  }

  function queueDiffRevertReminder(params: {
    path: string
    snapshotId?: string | null
    scope: 'hunk' | 'file'
    containsUserEdits?: boolean
    summary?: string
  }): string {
    const scopeLabel = params.scope === 'hunk' ? '逐块' : '整文件'
    const lines = [
      '<context_reminder>',
      `用户已在编辑器 Diff 视图中执行${scopeLabel}撤回：`,
      `- 文件：${params.path}`,
      `- 快照：${params.snapshotId || 'latest'}`,
      `- 含用户手动修改：${params.containsUserEdits ? '是（请保留用户手动改动，切勿盲目覆盖）' : '否'}`,
    ]
    if (params.summary) {
      lines.push(`- 变更摘要：${params.summary}`)
    }
    lines.push('请基于当前磁盘最新内容继续后续分析或修改。', '</context_reminder>')
    const reminder = lines.join('\n')
    queueContextReminder(reminder)
    return reminder
  }

  function dismissContextReminder(index: number): void {
    if (index < 0 || index >= pendingContextReminders.value.length) return
    pendingContextReminders.value = pendingContextReminders.value.filter((_, idx) => idx !== index)
  }

  function clearContextReminders(): void {
    pendingContextReminders.value = []
  }

  async function attachExternalFile(grantToken: string, sessionId?: string | null): Promise<string | null> {
    if (!grantToken) return null
    let sid = sessionId || activeSessionId.value
    if (!sid) {
      const created = await createSession('外部文件分析')
      sid = created.id
    }
    const res = await rpc.call<{ canonicalPath?: string; readOnlyAttached?: boolean }>('chat.attachExternalFile', {
      sessionId: sid,
      grantToken,
    })
    return res?.canonicalPath ?? null
  }

  return {
    sessions,
    activeSessionId,
    activeSession,
    activeMessages,
    activePlanSteps,
    activePlanReady,
    activeUsageLogs,
    activeTraces,
    isStreaming,
    streamingSessions,
    isSessionStreaming,
    permissionMode,
    workMode,
    selectedExpertId,
    selectedExpertName,
    setSessionExpert,
    confirmQueue,
    pendingConfirm,
    questionQueue,
    pendingQuestion,
    browserHandoffQueue,
    pendingBrowserHandoff,
    sandboxEgressQueue,
    pendingSandboxEgress,
    untrustedHooksPrompt,
    pendingContextReminders,
    trustWorkspaceHooks,
    dismissUntrustedHooks,
    queueContextReminder,
    queueDiffRevertReminder,
    dismissContextReminder,
    clearContextReminders,
    attachExternalFile,
    init,
    loadSessions,
    selectSession,
    createSession,
    bindActiveSessionWorkspace,
    enterTemporarySessionMode,
    renameSession,
    deleteSession,
    sendMessage,
    abort,
    respondToolConfirm,
    submitUserQuestionAnswer,
    completeBrowserHandoff,
    approveSandboxEgressDomain,
    dismissSandboxEgressAlert,
    compactSession,
    approvePlan,
    rejectPlan,
    dismissPlanReady,
    resumeInterrupted,
    regenerateLastTurn,
    undoSnapshot,
    markSnapshotUndone,
    loadSessionTelemetry,
  }
})
