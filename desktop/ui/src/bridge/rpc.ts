import { detectHostTransport, type HostTransport } from './transport.ts'
import type {
  AppSettings,
  BillingSummary,
  ChatMessage,
  ChatSession,
  DragDropGrantsResult,
  EditorDiffPreviewResult,
  EditorOpenResult,
  EditorStatResult,
  ModelInfo,
  RpcEvent,
  RpcRequest,
  RpcResponse,
  ThemeId,
} from './types'

type EventHandler<T = unknown> = (payload: T) => void

export interface RpcCallOptions {
  timeoutMs?: number
  signal?: AbortSignal
}

interface PendingCall {
  resolve: (value: unknown) => void
  reject: (reason: Error) => void
  timer: ReturnType<typeof setTimeout>
  cleanupAbort?: () => void
}

export const DEFAULT_TIMEOUT_MS = 30_000
export const SHORT_TIMEOUT_MS = 4_000
export const SHARED_BUFFER_THRESHOLD_BYTES = 1_048_576
const DEV_STORAGE_KEY = 'workfunny.dev.settings'

const DEV_UNSUPPORTED_WRITE_METHODS = new Set<string>([
  'editor.saveFile',
  'fs.saveFile',
  'fs.undo',
  'fs.undoSnapshot',
  'workspace.trust',
  'hooks.trustWorkspace',
  'ext.saveMcp',
  'ext.toggleMcp',
  'ext.deleteMcp',
  'ext.importMcpJson',
  'ext.installMarketplaceItem',
  'ext.installPlugin',
  'ext.togglePlugin',
  'ext.uninstallPlugin',
  'ext.trustPluginHooks',
  'ext.saveSkill',
  'ext.deleteSkill',
  'ext.saveExpert',
  'ext.deleteExpert',
  'ext.installExpertSeed',
  'app.installUpdate',
  'memory.save',
  'memory.delete',
  'knowledge.indexFolder',
  'knowledge.delete',
  'automation.save',
  'automation.toggle',
  'automation.delete',
  'automation.runNow',
  'sandbox.approveEgressDomain',
  'chat.attachExternalFile',
  'terminal.create',
  'terminal.write',
  'terminal.resize',
  'terminal.close',
])

function createAbortError(message = 'RPC request aborted'): Error {
  if (typeof DOMException !== 'undefined') {
    return new DOMException(message, 'AbortError')
  }
  const err = new Error(message)
  err.name = 'AbortError'
  return err
}

function createDevUnsupportedError(method: string): Error & { code: string } {
  const err = new Error(`DEV_UNSUPPORTED: '${method}' requires native WorkFunny Desktop host.`) as Error & {
    code: string
  }
  err.code = 'DEV_UNSUPPORTED'
  return err
}

export class RpcBridgeClient {
  private seq = 0
  private pending = new Map<string, PendingCall>()
  private listeners = new Map<string, Set<EventHandler>>()
  private initialized = false
  private devTimerIds: Array<ReturnType<typeof setTimeout>> = []
  private customTransport?: HostTransport
  private activeTransport?: HostTransport
  private unsubscribeTransport?: () => void

  public constructor(transport?: HostTransport) {
    this.customTransport = transport
  }

  private getTransport(): HostTransport {
    if (this.customTransport) return this.customTransport
    if (this.activeTransport) return this.activeTransport
    return detectHostTransport()
  }

  public get transportKind(): HostTransport['kind'] {
    return this.getTransport().kind
  }

  public get isWebView(): boolean {
    return this.getTransport().isNativeHost
  }

  public get supportsAdditionalObjects(): boolean {
    return this.getTransport().supportsAdditionalObjects
  }

  public init(): void {
    if (this.initialized) return
    this.initialized = true

    const transport = this.customTransport ?? detectHostTransport()
    this.activeTransport = transport
    this.unsubscribeTransport = transport.subscribe((raw) => {
      this.processParsedMessage(raw)
    })
  }

  public destroy(): void {
    if (!this.initialized) return
    this.initialized = false

    this.unsubscribeTransport?.()
    this.unsubscribeTransport = undefined
    this.activeTransport = undefined

    for (const call of this.pending.values()) {
      globalThis.clearTimeout(call.timer)
      call.cleanupAbort?.()
      call.reject(new Error('RPC bridge destroyed'))
    }
    this.pending.clear()
    for (const id of this.devTimerIds) {
      globalThis.clearTimeout(id)
    }
    this.devTimerIds = []
  }

  public on<T = unknown>(event: string, handler: EventHandler<T>): () => void {
    this.init()
    let set = this.listeners.get(event)
    if (!set) {
      set = new Set()
      this.listeners.set(event, set)
    }
    set.add(handler as EventHandler)
    return () => {
      set?.delete(handler as EventHandler)
    }
  }

  public async callShort<T = unknown>(
    method: string,
    params?: unknown,
    optionsOrTimeoutMs?: number | RpcCallOptions,
  ): Promise<T> {
    const opts: RpcCallOptions =
      typeof optionsOrTimeoutMs === 'number'
        ? { timeoutMs: optionsOrTimeoutMs }
        : {
            timeoutMs: optionsOrTimeoutMs?.timeoutMs ?? SHORT_TIMEOUT_MS,
            signal: optionsOrTimeoutMs?.signal,
          }
    return this.call<T>(method, params, opts)
  }

  public async callWithAdditionalObjects<T = unknown>(
    method: string,
    params: unknown,
    additionalObjects: unknown[],
    optionsOrTimeoutMs: number | RpcCallOptions = DEFAULT_TIMEOUT_MS,
  ): Promise<T> {
    this.init()

    const timeoutMs =
      typeof optionsOrTimeoutMs === 'number'
        ? optionsOrTimeoutMs
        : (optionsOrTimeoutMs?.timeoutMs ?? DEFAULT_TIMEOUT_MS)
    const signal = typeof optionsOrTimeoutMs === 'number' ? undefined : optionsOrTimeoutMs?.signal

    if (signal?.aborted) {
      throw createAbortError()
    }

    if (!this.isWebView) {
      return this.devFallback<T>(method, params, signal)
    }

    const transport = this.getTransport()
    const postWithObjects = transport.postMessageWithAdditionalObjects?.bind(transport)
    if (!transport.supportsAdditionalObjects || !postWithObjects) {
      return this.call<T>(method, params, optionsOrTimeoutMs)
    }

    const id = `req_${++this.seq}_${Date.now().toString(36)}`
    const request: RpcRequest = {
      type: 'req',
      id,
      method,
      params: params ?? {},
    }

    return new Promise<T>((resolve, reject) => {
      const cleanupPending = (): PendingCall | undefined => {
        const entry = this.pending.get(id)
        if (!entry) return undefined
        this.pending.delete(id)
        globalThis.clearTimeout(entry.timer)
        entry.cleanupAbort?.()
        return entry
      }

      const timer = globalThis.setTimeout(() => {
        const entry = cleanupPending()
        if (entry) {
          entry.reject(new Error(`RPC timeout (${method})`))
        }
      }, timeoutMs)

      let cleanupAbort: (() => void) | undefined
      if (signal) {
        const onAbort = () => {
          const entry = cleanupPending()
          if (!entry) return
          try {
            transport.postMessage({ type: 'cancel', id })
          } catch {
            // Ignore cancel failure
          }
          entry.reject(createAbortError())
        }
        signal.addEventListener('abort', onAbort, { once: true })
        cleanupAbort = () => signal.removeEventListener('abort', onAbort)
      }

      this.pending.set(id, {
        resolve: resolve as (value: unknown) => void,
        reject,
        timer,
        cleanupAbort,
      })

      try {
        postWithObjects(request, additionalObjects)
      } catch (err) {
        const entry = cleanupPending()
        if (entry) {
          entry.reject(err instanceof Error ? err : new Error(String(err)))
        }
      }
    })
  }

  public async issueDragDropGrants(files: File[]): Promise<DragDropGrantsResult> {
    if (!files || files.length === 0) {
      return { grants: [] }
    }
    return this.callWithAdditionalObjects<DragDropGrantsResult>(
      'host.issueDragDropGrants',
      { count: files.length },
      files,
    )
  }

  public async call<T = unknown>(
    method: string,
    params?: unknown,
    optionsOrTimeoutMs: number | RpcCallOptions = DEFAULT_TIMEOUT_MS,
  ): Promise<T> {
    this.init()

    const timeoutMs =
      typeof optionsOrTimeoutMs === 'number'
        ? optionsOrTimeoutMs
        : (optionsOrTimeoutMs?.timeoutMs ?? DEFAULT_TIMEOUT_MS)
    const signal = typeof optionsOrTimeoutMs === 'number' ? undefined : optionsOrTimeoutMs?.signal

    if (signal?.aborted) {
      throw createAbortError()
    }

    if (!this.isWebView) {
      return this.devFallback<T>(method, params, signal)
    }

    const id = `req_${++this.seq}_${Date.now().toString(36)}`
    const request: RpcRequest = {
      type: 'req',
      id,
      method,
      params: params ?? {},
    }

    return new Promise<T>((resolve, reject) => {
      const cleanupPending = (): PendingCall | undefined => {
        const entry = this.pending.get(id)
        if (!entry) return undefined
        this.pending.delete(id)
        globalThis.clearTimeout(entry.timer)
        entry.cleanupAbort?.()
        return entry
      }

      const timer = globalThis.setTimeout(() => {
        const entry = cleanupPending()
        if (entry) {
          entry.reject(new Error(`RPC timeout (${method})`))
        }
      }, timeoutMs)

      const transport = this.getTransport()
      let cleanupAbort: (() => void) | undefined
      if (signal) {
        const onAbort = () => {
          const entry = cleanupPending()
          if (!entry) return
          try {
            transport.postMessage({ type: 'cancel', id })
          } catch {
            // Ignore cancel postMessage failure during teardown
          }
          entry.reject(createAbortError())
        }
        signal.addEventListener('abort', onAbort, { once: true })
        cleanupAbort = () => signal.removeEventListener('abort', onAbort)
      }

      this.pending.set(id, {
        resolve: resolve as (value: unknown) => void,
        reject,
        timer,
        cleanupAbort,
      })

      try {
        const serialized = JSON.stringify(request)
        const encoded = new TextEncoder().encode(serialized)
        if (encoded.byteLength > SHARED_BUFFER_THRESHOLD_BYTES && method !== 'bridge.createUploadTicket') {
          void this.sendOverBlobUplink(id, encoded, timeoutMs, signal)
          return
        }
        transport.postMessage(request)
      } catch (err) {
        const entry = cleanupPending()
        if (entry) {
          entry.reject(err instanceof Error ? err : new Error(String(err)))
        }
      }
    })
  }

  private async sendOverBlobUplink(
    id: string,
    encoded: Uint8Array,
    timeoutMs: number,
    signal?: AbortSignal,
  ): Promise<void> {
    try {
      const ticketRes = await this.call<{ ticket?: string; uploadPath?: string }>(
        'bridge.createUploadTicket',
        { rpcRequestId: id, expectedByteLength: encoded.byteLength },
        { timeoutMs: Math.min(timeoutMs, 10_000), signal },
      )

      if (!this.pending.has(id) || signal?.aborted) {
        return
      }

      if (!ticketRes?.ticket || !ticketRes?.uploadPath) {
        throw new Error('BLOB_UPLOAD_FAILED: Missing ticket or uploadPath from host.')
      }

      const uploadUrl = `${ticketRes.uploadPath}?ticket=${encodeURIComponent(ticketRes.ticket)}`
      const resp = await fetch(uploadUrl, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: encoded as BodyInit,
        signal,
      })

      if (!resp.ok) {
        let detail = ''
        try {
          detail = await resp.text()
        } catch {
          // Ignore body read error
        }
        throw new Error(
          `BLOB_UPLOAD_FAILED: HTTP ${resp.status} ${resp.statusText}${detail ? ` - ${detail}` : ''}`,
        )
      }
    } catch (err) {
      const pendingCall = this.pending.get(id)
      if (!pendingCall) {
        return
      }
      this.pending.delete(id)
      globalThis.clearTimeout(pendingCall.timer)
      pendingCall.cleanupAbort?.()
      if (err instanceof Error && err.name === 'AbortError') {
        pendingCall.reject(err)
        return
      }
      const message = err instanceof Error ? err.message : String(err)
      pendingCall.reject(
        message.startsWith('BLOB_UPLOAD_FAILED:')
          ? err instanceof Error
            ? err
            : new Error(message)
          : new Error(`BLOB_UPLOAD_FAILED: ${message}`),
      )
    }
  }

  private processParsedMessage(raw: unknown): void {
    if (!raw || typeof raw !== 'object') return

    const msg = raw as Partial<RpcResponse> & Partial<RpcEvent>
    if (msg.type === 'res' && msg.id) {
      const call = this.pending.get(msg.id)
      if (!call) return
      this.pending.delete(msg.id)
      globalThis.clearTimeout(call.timer)
      call.cleanupAbort?.()

      if (msg.ok) {
        call.resolve(msg.data)
      } else {
        const errObj = msg.error
        const errMsg =
          typeof errObj === 'string'
            ? errObj
            : errObj && typeof errObj === 'object' && 'message' in errObj
              ? String(errObj.message)
              : 'Unknown RPC error'
        const err = new Error(errMsg) as Error & { code?: string }
        if (errObj && typeof errObj === 'object' && 'code' in errObj) {
          err.code = String(errObj.code)
        }
        call.reject(err)
      }
      return
    }

    if (msg.type === 'evt' && msg.event) {
      this.emitLocal(msg.event, msg.payload)
    }
  }

  private emitLocal(event: string, payload: unknown): void {
    const handlers = this.listeners.get(event)
    if (!handlers) return
    for (const handler of handlers) {
      try {
        handler(payload)
      } catch {
        // Keep other listeners isolated
      }
    }
  }

  // Graceful browser-only dev fallback when WebView2 is absent
  private devState = {
    settings: this.loadDevSettings(),
    user: null as { id: string; email: string; phone?: string | null; displayName: string; role: string } | null,
    billing: {
      planCode: 'free',
      planName: '个人免费版',
      expiresAt: null,
      creditsBalance: 200,
      checkedInToday: false,
      nextCheckinCredits: 100,
      monthlyCreditsLimit: 0,
    } as BillingSummary,
    sessions: [
      {
        id: 'dev-session-1',
        title: '欢迎使用 WorkFunny Desktop',
        modelId: 'glm-5.3-high',
        updatedAt: new Date().toISOString(),
      },
    ] as ChatSession[],
    messages: new Map<string, ChatMessage[]>(),
    models: [
      { id: 'glm-5.3-high', displayName: 'GLM-5.3 High', creditMultiplier: 1.0, minPlanCode: 'free', accessible: true },
      { id: 'deepseek-v3', displayName: 'DeepSeek V3', creditMultiplier: 0.8, minPlanCode: 'free', accessible: true },
      { id: 'claude-3-7-sonnet', displayName: 'Claude 3.7 Sonnet', creditMultiplier: 2.5, minPlanCode: 'pro', accessible: true },
    ] as ModelInfo[],
    abortController: null as { aborted: boolean } | null,
  }

  private loadDevSettings(): AppSettings {
    try {
      const saved = localStorage.getItem(DEV_STORAGE_KEY)
      if (saved) {
        const parsed = JSON.parse(saved) as Partial<AppSettings>
        return {
          theme: (parsed.theme as ThemeId) || 'warm-jade',
          apiBaseUrl: parsed.apiBaseUrl || 'https://work.funny.gs.cn',
          permissionMode: parsed.permissionMode ?? 'default',
        }
      }
    } catch {
      // ignore storage errors
    }
    return { theme: 'warm-jade', apiBaseUrl: 'https://work.funny.gs.cn', permissionMode: 'default' }
  }

  private async devFallback<T>(method: string, params?: unknown, signal?: AbortSignal): Promise<T> {
    if (signal?.aborted) {
      throw createAbortError()
    }

    if (DEV_UNSUPPORTED_WRITE_METHODS.has(method)) {
      throw createDevUnsupportedError(method)
    }

    const p = (params ?? {}) as Record<string, unknown>

    switch (method) {
      case 'app.uiReady':
      case 'app.heartbeat':
      case 'app.applyUiUpdate':
        return { ok: true, mode: 'browser-dev' } as T
      case 'app.windowControl':
        return { ok: true } as T
      case 'app.getSettings':
        return { ...this.devState.settings } as T
      case 'app.saveSettings': {
        this.devState.settings = {
          theme: (p.theme as ThemeId) ?? this.devState.settings.theme,
          apiBaseUrl: (p.apiBaseUrl as string) ?? this.devState.settings.apiBaseUrl,
          permissionMode: (p.permissionMode as AppSettings['permissionMode']) ?? this.devState.settings.permissionMode ?? 'default',
        }
        try {
          localStorage.setItem(DEV_STORAGE_KEY, JSON.stringify(this.devState.settings))
        } catch {
          // ignore
        }
        return { ...this.devState.settings } as T
      }
      case 'auth.getRegistrationConfig':
        return {
          emailRegistrationEnabled: true,
          emailVerificationRequired: false,
          smsRegistrationEnabled: true,
          smsLoginEnabled: true,
          activeSmsProvider: 'aliyun',
          allowPublicRegistration: true,
        } as T
      case 'auth.sendSmsCode':
      case 'auth.sendEmailCode':
        return { sent: true } as T
      case 'auth.resetPassword':
        return { reset: true } as T
      case 'auth.me':
        return this.devState.user as T
      case 'auth.login':
      case 'auth.loginSms':
      case 'auth.register': {
        const phone = p.phone ? String(p.phone).trim() : null
        const email = String(p.email || (phone ? `p_${phone}@phone.workfunny.local` : 'demo@workfunny.cn'))
        const displayName = String(p.displayName || phone || email.split('@')[0] || 'WorkFunny User')
        this.devState.user = { id: 'dev-user-1', email, phone, displayName, role: 'personal' }
        this.emitLocal('billing.updated', { ...this.devState.billing })
        return {
          token: 'dev-jwt-token',
          member: this.devState.user,
          creditsBalance: this.devState.billing.creditsBalance,
          planCode: this.devState.billing.planCode,
        } as T
      }
      case 'auth.logout':
        this.devState.user = null
        return { ok: true } as T
      case 'billing.summary':
        return { ...this.devState.billing } as T
      case 'billing.checkin': {
        if (this.devState.billing.checkedInToday) {
          const err = new Error('今日已签到') as Error & { code?: string }
          err.code = 'ALREADY_CHECKED_IN'
          throw err
        }
        this.devState.billing.checkedInToday = true
        this.devState.billing.creditsBalance += 100
        this.emitLocal('billing.updated', { ...this.devState.billing })
        return {
          awardedCredits: 100,
          newBalance: this.devState.billing.creditsBalance,
          checkedInToday: true,
        } as T
      }
      case 'billing.redeemCode': {
        const rawCode = String(p.code || '').trim().toUpperCase()
        if (!rawCode || rawCode.length < 8) {
          const err = new Error('请输入有效的 16 位卡密兑换码') as Error & { code?: string }
          err.code = 'INVALID_CODE'
          throw err
        }
        const added = 10000
        this.devState.billing.creditsBalance += added
        this.emitLocal('billing.updated', { ...this.devState.billing })
        return {
          code: rawCode,
          creditsAdded: added,
          newBalance: this.devState.billing.creditsBalance,
          title: '体验卡密礼包',
          redeemedAt: new Date().toISOString(),
        } as T
      }
      case 'billing.customerService':
        return [
          {
            id: 'cs-wx',
            channelType: 'wechat',
            accountName: 'WorkFunny 官方客服小助',
            accountIdVal: 'WF_Support_01',
            serviceHours: '09:00 - 22:00',
            instructions: '添加微信请备注【购买卡密】，转账后专席立即发送 16 位激活码。',
            isActive: true,
            sortOrder: 1,
          },
          {
            id: 'cs-qq',
            channelType: 'qq',
            accountName: 'WorkFunny 商务与技术支持',
            accountIdVal: '384910284',
            serviceHours: '09:00 - 23:00',
            instructions: '支持个人购卡、团队批量采购与增值税专用发票对接。',
            isActive: true,
            sortOrder: 2,
          },
        ] as T
      case 'billing.models':
        return { data: this.devState.models } as T
      case 'billing.transactions':
        return {
          items: [
            {
              id: 'tx-dev-1',
              amount: 200,
              balanceAfter: 200,
              txType: 'signup_bonus',
              remark: '新用户注册体验积分',
              createdAt: new Date().toISOString(),
            },
          ],
          total: 1,
        } as T
      case 'billing.localUsage':
      case 'chat.getUsageLogs':
        return [
          {
            id: 'usage-dev-1',
            sessionId: String(p.sessionId || 'dev-session-1'),
            turnId: 'turn-dev-1',
            stepIndex: 1,
            modelId: 'glm-5.3-high',
            promptTokens: 820,
            completionTokens: 210,
            cachedTokens: 120,
            durationMs: 950,
            tokPerSec: 221.05,
            estimatedCredits: 0.72,
            toolNames: ['rg_search', 'read_file'],
            createdAt: new Date().toISOString(),
          },
        ] as T
      case 'app.checkUpdate':
        return { currentVersion: '3.2.0', update: null } as T
      case 'app.downloadUpdate':
        return { started: true } as T
      case 'model.status':
        return [
          { modelId: 'sherpa-onnx', displayName: '离线实时语音识别模型 (sherpa-onnx + Silero VAD)', installed: false, localDirectory: '%LocalAppData%\\WorkFunny\\models\\sherpa-onnx', estimatedSizeMb: 92 },
          { modelId: 'ocr', displayName: '本地高精度离线 OCR 模型 (PP-OCRv6)', installed: false, localDirectory: '%LocalAppData%\\WorkFunny\\models\\ocr', estimatedSizeMb: 28 },
        ] as T
      case 'model.download':
        return { modelId: String(p.modelId || 'sherpa-onnx'), installed: true, localDirectory: '%LocalAppData%\\WorkFunny\\models', estimatedSizeMb: 92 } as T
      case 'voice.status':
        return { modelInstalled: true, isRecording: false, modelDirectory: '%LocalAppData%\\WorkFunny\\models\\sherpa-onnx' } as T
      case 'voice.ensureModel':
        return { modelInstalled: true, isRecording: false, modelDirectory: '%LocalAppData%\\WorkFunny\\models\\sherpa-onnx' } as T
      case 'voice.start':
        this.emitLocal('voice.state', { isRecording: true, state: 'listening', message: '正在聆听…' })
        this.emitLocal('voice.level', { level: 0.45 })
        this.emitLocal('voice.partial', { text: '正在识别离线语音测试', isSpeechDetected: true })
        return { modelInstalled: true, isRecording: true, modelDirectory: '%LocalAppData%\\WorkFunny\\models\\sherpa-onnx' } as T
      case 'voice.stop':
        this.emitLocal('voice.state', { isRecording: false, state: 'idle', message: '语音输入已停止' })
        this.emitLocal('voice.final', { text: '帮我整理今天的工作周报', autoSend: false })
        return { modelInstalled: true, isRecording: false, modelDirectory: '%LocalAppData%\\WorkFunny\\models\\sherpa-onnx' } as T
      case 'ocr.recognize':
        return { text: '【本地 OCR 示例文本】质检单编号：QC-2026-1201 合格率 99.6%', lines: [{ text: '质检单编号：QC-2026-1201', score: 0.99 }], durationMs: 85, usedOcr: true } as T
      case 'chat.listSessions':
        return { sessions: [...this.devState.sessions] } as T
      case 'chat.createSession': {
        const s: ChatSession = {
          id: `dev-session-${Date.now()}`,
          title: String(p.title || '新对话'),
          modelId: String(p.modelId || 'glm-5.3-high'),
          updatedAt: new Date().toISOString(),
        }
        this.devState.sessions.unshift(s)
        return s as T
      }
      case 'chat.deleteSession': {
        const id = String(p.sessionId || '')
        this.devState.sessions = this.devState.sessions.filter((s) => s.id !== id)
        this.devState.messages.delete(id)
        return { ok: true } as T
      }
      case 'chat.renameSession': {
        const id = String(p.sessionId || '')
        const title = String(p.title || '').trim()
        const target = this.devState.sessions.find((s) => s.id === id)
        if (target && title) {
          target.title = title.slice(0, 80)
          target.updatedAt = new Date().toISOString()
        }
        return (target ?? { id, title, updatedAt: new Date().toISOString() }) as T
      }
      case 'chat.getMessages':
      case 'chat.getSession': {
        const id = String(p.sessionId || '')
        const session = this.devState.sessions.find((s) => s.id === id)
        return { session, messages: this.devState.messages.get(id) ?? [] } as T
      }
      case 'fs.listWorkspaces':
        return {
          workspaces: [
            { id: 'dev-ws-1', path: 'D:\\Work\\VibeCode\\WorkFunny', name: 'WorkFunny', lastOpenedAt: new Date().toISOString() },
          ],
          activeWorkspaceId: 'dev-ws-1',
        } as T
      case 'fs.selectWorkspace':
      case 'fs.openWorkspace':
      case 'fs.switchWorkspace':
        return {
          id: 'dev-ws-1',
          path: String(p.path || 'D:\\Work\\VibeCode\\WorkFunny'),
          name: 'WorkFunny',
          lastOpenedAt: new Date().toISOString(),
        } as T
      case 'fs.listDir': {
        const dirPath = String(p.path || 'D:\\Work\\VibeCode\\WorkFunny')
        const entries =
          dirPath.endsWith('desktop')
            ? [
                { name: 'ui', path: `${dirPath}\\ui`, relativePath: 'desktop/ui', isDirectory: true },
                { name: 'WorkFunny.Desktop.sln', path: `${dirPath}\\WorkFunny.Desktop.sln`, relativePath: 'desktop/WorkFunny.Desktop.sln', isDirectory: false, size: 2048 },
              ]
            : [
                { name: 'desktop', path: `${dirPath}\\desktop`, relativePath: 'desktop', isDirectory: true },
                { name: 'docs', path: `${dirPath}\\docs`, relativePath: 'docs', isDirectory: true },
                { name: 'README.md', path: `${dirPath}\\README.md`, relativePath: 'README.md', isDirectory: false, size: 4200 },
                { name: 'process.md', path: `${dirPath}\\process.md`, relativePath: 'process.md', isDirectory: false, size: 18400 },
              ]
        return { path: dirPath, entries } as T
      }
      case 'fs.findFiles': {
        const q = String(p.query || '').toLowerCase()
        const sample = [
          'desktop/ui/src/App.vue',
          'desktop/ui/src/bridge/rpc.ts',
          'desktop/ui/src/components/ChatWorkspace.vue',
          'desktop/ui/src/components/RightPanel.vue',
          'docs/DESKTOP_NEXT_TECH_SPEC.md',
          'process.md',
        ]
        return {
          files: sample
            .filter((f) => !q || f.toLowerCase().includes(q))
            .map((relativePath) => ({
              name: relativePath.split('/').pop() || relativePath,
              path: `D:\\Work\\VibeCode\\WorkFunny\\${relativePath.replace(/\//g, '\\')}`,
              relativePath,
              isDirectory: false,
            })),
        } as T
      }
      case 'fs.readFile': {
        const filePath = String(p.path || 'README.md')
        return {
          path: filePath,
          relativePath: filePath.split(/[\\/]/).pop() || filePath,
          content: `# ${filePath}\n\n浏览器预览模式示例文件内容。\n\n\`\`\`ts\nexport const hello = 'WorkFunny Desktop Next';\n\`\`\`\n`,
          encoding: 'utf-8',
          totalLines: 7,
        } as T
      }
      case 'editor.openFile': {
        const filePath = String(p.path || 'README.md')
        const rel = filePath.split(/[\\/]/).pop() || filePath
        const ext = rel.split('.').pop()?.toLowerCase() || ''
        const lang = ext === 'ts' || ext === 'tsx' ? 'typescript' : ext === 'md' ? 'markdown' : 'plaintext'
        const content = `// 浏览器只读预览模式 (${rel})\nexport const hello = 'WorkFunny Desktop Next'\n`
        const res: EditorOpenResult = {
          path: filePath,
          relativePath: rel,
          content,
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'dev-etag-1',
          sizeBytes: content.length,
          lastModifiedUtc: new Date().toISOString(),
          language: lang,
        }
        return res as T
      }
      case 'editor.stat': {
        const paths = Array.isArray(p.paths) ? p.paths.map((item) => String(item)) : []
        const now = new Date().toISOString()
        const res: EditorStatResult = {
          items: paths.map((path) => ({
            path,
            exists: true,
            etag: 'dev-etag-1',
            sizeBytes: 128,
            lastModifiedUtc: now,
          })),
        }
        return res as T
      }
      case 'editor.getDiffPreview': {
        const filePath = String(p.path || 'README.md')
        const res: EditorDiffPreviewResult = {
          path: filePath,
          snapshotId: String(p.snapshotId || 'dev-snapshot-1'),
          originalContent: '// 原始快照内容\nexport const hello = "before"\n',
          currentContent: '// 当前内容\nexport const hello = "after"\n',
          unifiedDiff: '',
          containsUserEdits: false,
          binary: false,
          encodingName: 'utf-8',
          baselineCreatedAtUtc: new Date().toISOString(),
          lastUserSaveAtUtc: null,
        }
        return res as T
      }
      case 'workspace.getTrustStatus':
      case 'hooks.getWorkspaceStatus': {
        const wsPath = String(p.workspacePath || 'D:\\Work\\VibeCode\\WorkFunny')
        return {
          workspacePath: wsPath,
          canonicalPath: wsPath,
          isTrusted: false,
          trustedAtUtc: null,
          reason: 'browser-dev',
        } as T
      }
      case 'lsp.status':
        return {
          workspacePath: (p.workspacePath as string) ?? null,
          workspaceTrusted: false,
          activeLanguages: [],
        } as T
      case 'lsp.diagnostics':
        return {
          path: String(p.path || ''),
          freshness: 'unknown',
          bufferDirty: false,
          resultId: null,
          diagnostics: [],
          summary: { errorCount: 0, warningCount: 0, informationCount: 0, hintCount: 0 },
          source: 'browser-dev',
        } as T
      case 'lsp.definition':
      case 'lsp.references':
        return { locations: [], source: 'browser-dev', bufferDirty: false } as T
      case 'lsp.symbols':
        return { symbols: [], source: 'browser-dev' } as T
      case 'lsp.completion':
        return {
          items: [],
          isIncomplete: false,
          source: 'browser-dev',
          documentVersion: null,
        } as T
      case 'lsp.hover':
        return { found: false, markdown: '', source: 'browser-dev', bufferDirty: false } as T
      case 'lsp.didOpen':
      case 'lsp.didChange':
        return {
          accepted: false,
          documentOwner: 'Editor',
          version: Number(p.version ?? 0),
          diagnosticsPending: false,
        } as T
      case 'lsp.didClose':
        return {
          closed: false,
          documentOwner: 'None',
        } as T
      case 'app.openLogsDir':
      case 'app.revealDiagnosticExport':
      case 'fs.openInExplorer':
      case 'tool.confirm':
        return { ok: true } as T
      case 'ext.listSkills':
        return {
          skills: [
            { name: 'code-review', description: '代码审查与安全边界检查规范', content: '# Code Review\n检查空指针、越界、并发与异常处理。' },
            { name: 'excel-audit', description: 'Excel 检验表与台账核对技能', content: '# Excel Audit\n使用 office_read 解析工作表并核对汇总口径。' },
          ],
        } as T
      case 'ext.getSkillContent':
        return { name: String(p.name || 'skill'), description: '示例技能', content: '# Skill\n示例技能内容。' } as T
      case 'ext.listExperts':
        return {
          experts: [
            {
              id: 'exp-architect',
              name: '.NET & Vue 全栈架构师',
              description: '专注系统架构评审、接口契约设计与性能优化',
              systemPrompt: '你是资深 .NET 10 与 Vue 3 架构师，回答简洁、结构化并给出可执行代码。',
              defaultModel: 'glm-5.3-high',
              enabledSkills: ['code-review'],
              enabledMcps: [],
            },
          ],
        } as T
      case 'ext.listMcps':
        return {
          servers: [
            {
              name: 'filesystem',
              transport: 'stdio',
              command: 'npx',
              args: ['-y', '@modelcontextprotocol/server-filesystem', 'D:\\Work'],
              enabled: true,
              status: 'connected',
              tools: ['read_file', 'list_directory'],
            },
          ],
        } as T
      case 'ext.testMcp':
        return { ok: true, status: 'connected', tools: ['ping', 'inspect'] } as T
      case 'ext.listExpertSeeds':
        return [
          {
            id: 'seed-dev-dotnet-architect',
            category: '软件研发与架构',
            name: '.NET 10 首席架构师',
            description: '专注 C# 14 / .NET 10 架构设计、性能优化与 ReadyToRun',
            systemPrompt: '你是资深 .NET 10 架构师。',
            tags: ['dotnet', 'csharp'],
            recommendedSkills: ['code-review'],
          },
          {
            id: 'seed-office-excel-master',
            category: '办公文档与效率',
            name: 'Excel 公式与台账核对大师',
            description: '擅长 office_read / office_update_excel 复杂多表汇总',
            systemPrompt: '你是资深 Excel 数据专家。',
            tags: ['excel', 'office'],
            recommendedSkills: [],
          },
        ] as T
      case 'ext.getExpertSeedCategories':
        return ['软件研发与架构', '办公文档与效率'] as T
      case 'ext.getMarketplace':
        return {
          items: [
            {
              id: 'mcp-tencent-docs',
              kind: 'mcp',
              name: '腾讯文档 MCP',
              description: '连接腾讯文档在线表格、文档与权限管理，支持读写与检索。',
              author: '腾讯文档 / 生态',
              category: '办公协同',
              tags: ['mcp', '中文生态'],
              payloadJson: JSON.stringify({ name: 'tencent-docs', transport: 'stdio', command: 'npx', args: ['-y', 'tencent-docs-mcp'], env: { TENCENT_DOCS_TOKEN: '' }, enabled: true }),
              configSchema: [{ key: 'TENCENT_DOCS_TOKEN', label: '腾讯文档 Token', placeholder: '请输入 Token', required: true, secret: true }],
            },
            {
              id: 'mcp-feishu-lark',
              kind: 'mcp',
              name: '飞书文档 / 多维表格 MCP',
              description: '读写飞书云文档、Wiki 与多维表格。',
              author: 'Feishu / Lark',
              category: '办公协同',
              tags: ['mcp', '飞书'],
              payloadJson: JSON.stringify({ name: 'feishu', transport: 'stdio', command: 'npx', args: ['-y', '@larksuiteoapi/lark-mcp', 'mcp'], env: { FEISHU_APP_ID: '', FEISHU_APP_SECRET: '' }, enabled: true }),
              configSchema: [
                { key: 'FEISHU_APP_ID', label: 'App ID', placeholder: 'cli_xxx', required: true, secret: false },
                { key: 'FEISHU_APP_SECRET', label: 'App Secret', placeholder: 'Secret', required: true, secret: true },
              ],
            },
            { id: 'mkt-skill-sql', kind: 'skill', name: 'SQL 性能调优专家', description: 'PostgreSQL / SQLite 执行计划分析与索引优化指南', author: 'WorkFunny', tags: ['database'] },
            { id: 'mkt-exp-qa', kind: 'expert', name: '自动化测试工程师', description: '擅长 xUnit / Vitest / Playwright 边界测试生成', author: 'WorkFunny', tags: ['testing'] },
          ],
        } as T
      case 'memory.list':
      case 'memory.search':
        return {
          memories: [
            { id: 'mem-1', category: 'preference', content: '回复代码时优先使用 TypeScript 严格模式与中文注释。', createdAt: new Date().toISOString() },
            { id: 'mem-2', category: 'project', content: 'WorkFunny Desktop Next 采用 .NET 10 + WebView2 + Vue 3 架构。', createdAt: new Date().toISOString() },
          ],
        } as T
      case 'knowledge.list':
      case 'knowledge.search':
        return {
          docs: [
            { id: 'doc-1', title: 'DESKTOP_NEXT_TECH_SPEC.md', path: 'docs/DESKTOP_NEXT_TECH_SPEC.md', snippet: '全屏舒展三栏布局 + 克制液态玻璃 + 3 套内建主题…', indexedAt: new Date().toISOString() },
          ],
        } as T
      case 'automation.list':
        return {
          automations: [
            { id: 'auto-1', name: '每日代码质量巡检', prompt: '扫描工作区最近改动并生成简报', schedule: '0 9 * * *', enabled: true, lastRunAt: new Date().toISOString() },
          ],
        } as T
      case 'automation.listRuns':
        return {
          runs: [
            { id: 'run-1', automationId: String(p.automationId || 'auto-1'), status: 'success', output: '巡检完成，共扫描 14 个文件。', startedAt: new Date().toISOString(), finishedAt: new Date().toISOString() },
          ],
        } as T
      case 'terminal.list':
        return { sessions: [] } as T
      case 'chat.abort':
        if (this.devState.abortController) {
          this.devState.abortController.aborted = true
        }
        return { ok: true } as T
      case 'chat.send': {
        const sessionId = String(p.sessionId || this.devState.sessions[0]?.id || 'dev-session-1')
        const content = String(p.content || p.message || '')
        const turnId = `turn_${Date.now()}`
        const ctrl = { aborted: false }
        this.devState.abortController = ctrl

        const replyChunks = [
          '已收到你的请求：**',
          content.slice(0, 40) || '你好',
          '**\n\n当前处于浏览器预览模式（未检测到 `window.chrome.webview`）。\n\n```typescript\n// JSON-RPC 2.0 双向桥接已就绪\nconst res = await rpc.call("billing.summary");\nconsole.log(res.creditsBalance);\n```\n\n接入 WPF + WebView2 宿主后，将自动连接真实 `.NET 10` 本地内核与云端模型网关。',
        ]

        let delay = 80
        replyChunks.forEach((chunk) => {
          const tid = globalThis.setTimeout(() => {
            if (ctrl.aborted) return
            this.emitLocal('chat.delta', { sessionId, turnId, text: chunk })
          }, delay)
          this.devTimerIds.push(tid)
          delay += 120
        })

        const doneTid = globalThis.setTimeout(() => {
          if (ctrl.aborted) {
            this.emitLocal('chat.error', { sessionId, turnId, code: 'ABORTED', message: '已中止生成' })
            return
          }
          const usageSummary = { stepCount: 1, promptTokens: 420, completionTokens: 138, cachedTokens: 64, totalDurationMs: 420, estimatedCredits: 0.45 }
          this.emitLocal('chat.stepUsage', {
            id: `usage_${Date.now()}`,
            sessionId,
            turnId,
            stepIndex: 1,
            modelId: String(p.modelId || 'glm-5.3-high'),
            promptTokens: 420,
            completionTokens: 138,
            cachedTokens: 64,
            durationMs: 420,
            tokPerSec: 328.5,
            estimatedCredits: 0.45,
            toolNames: [],
            createdAt: new Date().toISOString(),
          })
          this.devState.billing.creditsBalance = Math.max(0, this.devState.billing.creditsBalance - 2)
          this.emitLocal('billing.updated', { ...this.devState.billing })
          this.emitLocal('chat.done', { sessionId, turnId, usageSummary })
        }, delay + 60)
        this.devTimerIds.push(doneTid)

        return { turnId } as T
      }
      default:
        return {} as T
    }
  }
}

export const rpc = new RpcBridgeClient()

export function rpcCall<T = unknown>(
  method: string,
  params?: unknown,
  optionsOrTimeoutMs: number | RpcCallOptions = DEFAULT_TIMEOUT_MS,
): Promise<T> {
  return rpc.call<T>(method, params, optionsOrTimeoutMs)
}

export function callWithAdditionalObjects<T = unknown>(
  method: string,
  params: unknown,
  additionalObjects: unknown[],
  optionsOrTimeoutMs: number | RpcCallOptions = DEFAULT_TIMEOUT_MS,
): Promise<T> {
  return rpc.callWithAdditionalObjects<T>(method, params, additionalObjects, optionsOrTimeoutMs)
}

export function onHostEvent<T = unknown>(event: string, handler: EventHandler<T>): () => void {
  return rpc.on<T>(event, handler)
}
