import { defineStore } from 'pinia'
import { ref } from 'vue'
import { rpc } from '@/bridge/rpc'
import type {
  ActiveViewId,
  AppSettings,
  AppUpdateAvailablePayload,
  AppUpdateProgressPayload,
  ModelDownloadProgressPayload,
  ModelStatusInfo,
  PermissionMode,
  ThemeId,
} from '@/bridge/types'

export interface ContextMenuItem {
  id: string
  label: string
  danger?: boolean
  disabled?: boolean
  action: () => void
}

export interface ContextMenuState {
  visible: boolean
  x: number
  y: number
  items: ContextMenuItem[]
}

export interface ConfirmDialogOptions {
  title: string
  message: string
  confirmText?: string
  cancelText?: string
  danger?: boolean
}

export interface ConfirmDialogState extends ConfirmDialogOptions {
  open: boolean
}

export type BillingModalTab = 'redeem' | 'packs' | 'service' | 'history'

export const OFFICIAL_GATEWAY_URL = 'https://work.funny.gs.cn'

export const THEME_OPTIONS: Array<{ id: ThemeId; name: string; subtitle: string; swatch: string }> = [
  {
    id: 'warm-jade',
    name: '静水宣纸 · 松墨绿（官网同款）',
    subtitle: '默认日间画布，宣纸暖白、亚麻侧栏与深松墨绿点缀',
    swatch: 'linear-gradient(135deg, #FAF9F5 0%, #F2EFE9 55%, #1B4D3E 100%)',
  },
  {
    id: 'apple-glacier',
    name: '苹果冰川 · 液态玻璃',
    subtitle: '清透冷银白与 macOS 冰川蓝通透玻璃质感',
    swatch: 'linear-gradient(135deg, #F7F9FC 0%, #E4ECF6 55%, #0071E3 100%)',
  },
  {
    id: 'quiet-luxury',
    name: '暖瓷宣纸 · 陶土铜',
    subtitle: '温润象牙瓷白底色与柔和赤陶铜点缀，护眼舒适',
    swatch: 'linear-gradient(135deg, #FAF8F5 0%, #F2EFE8 55%, #C2633A 100%)',
  },
  {
    id: 'nord-frost',
    name: '北欧雪松 · 冰湖蓝',
    subtitle: 'Nord 极地雪白与冷静钢蓝，清爽利落适合长时间阅读',
    swatch: 'linear-gradient(135deg, #F8FAFC 0%, #E3E9F0 55%, #5E81AC 100%)',
  },
  {
    id: 'antigravity-dark',
    name: '极夜曜黑 · 纯净白字',
    subtitle: 'Antigravity 风格中性曜黑画布、高对比白字与极客钴蓝',
    swatch: 'linear-gradient(135deg, #121316 0%, #1D2025 55%, #4F8FF7 100%)',
  },
  {
    id: 'tokyo-night',
    name: '东京之夜 · 霓虹靛紫',
    subtitle: 'Tokyo Night 经典深邃靛蓝夜幕与高饱和护眼语法高亮',
    swatch: 'linear-gradient(135deg, #16161E 0%, #1F2335 55%, #7AA2F7 100%)',
  },
  {
    id: 'obsidian-jade',
    name: '深空曜石 · 翡翠冷光',
    subtitle: '高对比深邃曜石底色与翡翠青冷光',
    swatch: 'linear-gradient(135deg, #0E1218 0%, #171E29 55%, #2DD4BF 100%)',
  },
  {
    id: 'velvet-gold',
    name: '黑曜流金 · 缎面香槟',
    subtitle: '纯净黑曜石石墨底色、暖白文字与拉丝香槟金微光',
    swatch: 'linear-gradient(135deg, #111215 0%, #1C1D22 55%, #E0A96D 100%)',
  },
]

const RIGHT_PANEL_WIDTH_KEY = 'workfunny.rightPanelWidth'

function loadRightPanelWidth(): number {
  try {
    const raw = localStorage.getItem(RIGHT_PANEL_WIDTH_KEY)
    const parsed = raw ? Number(raw) : 320
    if (Number.isFinite(parsed) && parsed >= 240 && parsed <= 680) {
      return parsed
    }
  } catch {
    // ignore storage errors
  }
  return 320
}

export function isQuickAskWindow(): boolean {
  if (typeof window === 'undefined') return false
  const pathname = (window.location?.pathname || '').toLowerCase()
  const search = (window.location?.search || '').toLowerCase()
  const datasetKind =
    typeof document !== 'undefined' ? document.documentElement?.dataset?.windowKind : undefined
  return (
    pathname.endsWith('/quick-ask.html') ||
    pathname.endsWith('quick-ask.html') ||
    search.includes('window=quick-ask') ||
    datasetKind === 'quick-ask'
  )
}

export const useAppStore = defineStore('app', () => {
  const theme = ref<ThemeId>('warm-jade')
  const apiBaseUrl = ref<string>(OFFICIAL_GATEWAY_URL)
  const sidebarCollapsed = ref(false)
  const permissionMode = ref<PermissionMode>('default')
  const rightPanelCollapsed = ref(false)
  const rightPanelExpanded = ref(false)
  const rightPanelWidth = ref(loadRightPanelWidth())
  const uiZoom = ref(loadUiZoom())
  const activeView = ref<ActiveViewId>('chat')
  const isMaximized = ref(false)
  const editorFocused = ref(false)
  const settingsModalOpen = ref(false)
  const authModalOpen = ref(false)
  const billingModalOpen = ref(false)
  const billingModalTab = ref<BillingModalTab>('redeem')
  const toastMessage = ref<string | null>(null)
  const confirmDialog = ref<ConfirmDialogState>({
    open: false,
    title: '',
    message: '',
    confirmText: '确认删除',
    cancelText: '取消',
    danger: true,
  })
  const uiUpdateReady = ref<{ version?: string } | null>(null)
  const appUpdateAvailable = ref<AppUpdateAvailablePayload | null>(null)
  const appUpdateProgress = ref<AppUpdateProgressPayload | null>(null)
  const appUpdateDismissed = ref(false)
  const modelStatuses = ref<ModelStatusInfo[]>([])
  const modelDownloadProgress = ref<ModelDownloadProgressPayload | null>(null)
  const contextMenu = ref<ContextMenuState>({
    visible: false,
    x: 0,
    y: 0,
    items: [],
  })

  let toastTimer: ReturnType<typeof setTimeout> | null = null
  let toastRemainingMs = 2600
  let toastStartedAt = 0
  let unsubWindowState: (() => void) | null = null
  let pendingConfirmResolver: ((confirmed: boolean) => void) | null = null

  function applyTheme(nextTheme: ThemeId): void {
    theme.value = nextTheme
    if (typeof document !== 'undefined') {
      document.documentElement.setAttribute('data-theme', nextTheme)
    }
  }

  function clearToastTimer(): void {
    if (toastTimer !== null) {
      clearTimeout(toastTimer)
      toastTimer = null
    }
  }

  function scheduleToastDismiss(delayMs: number): void {
    clearToastTimer()
    toastRemainingMs = Math.max(400, delayMs)
    toastStartedAt = Date.now()
    toastTimer = setTimeout(() => {
      toastMessage.value = null
      toastTimer = null
    }, toastRemainingMs)
  }

  function showToast(msg: string, durationMs = 2600): void {
    toastMessage.value = msg
    scheduleToastDismiss(durationMs)
  }

  function pauseToast(): void {
    if (!toastMessage.value || toastTimer === null) return
    const elapsed = Date.now() - toastStartedAt
    toastRemainingMs = Math.max(800, toastRemainingMs - elapsed)
    clearToastTimer()
  }

  function resumeToast(): void {
    if (!toastMessage.value || toastTimer !== null) return
    scheduleToastDismiss(toastRemainingMs)
  }

  function dismissToast(): void {
    clearToastTimer()
    toastMessage.value = null
  }

  function requestConfirm(options: ConfirmDialogOptions): Promise<boolean> {
    if (pendingConfirmResolver) {
      const prev = pendingConfirmResolver
      pendingConfirmResolver = null
      prev(false)
    }
    confirmDialog.value = {
      open: true,
      title: options.title,
      message: options.message,
      confirmText: options.confirmText ?? '确认删除',
      cancelText: options.cancelText ?? '取消',
      danger: options.danger ?? true,
    }
    return new Promise<boolean>((resolve) => {
      pendingConfirmResolver = resolve
    })
  }

  function openBillingModal(tab: BillingModalTab = 'redeem'): void {
    billingModalTab.value = tab
    billingModalOpen.value = true
  }

  function resolveConfirm(confirmed: boolean): void {
    if (confirmDialog.value.open) {
      confirmDialog.value = { ...confirmDialog.value, open: false }
    }
    if (pendingConfirmResolver) {
      const resolver = pendingConfirmResolver
      pendingConfirmResolver = null
      resolver(confirmed)
    }
  }

  async function init(): Promise<void> {
    rpc.init()
    unsubWindowState?.()
    unsubWindowState = rpc.on<{ maximized?: boolean; isMaximized?: boolean }>('app.windowState', (payload) => {
      isMaximized.value = Boolean(payload?.maximized ?? payload?.isMaximized)
    })

    rpc.on<{ version?: string; uiVersion?: string }>('ui.updateReady', (payload) => {
      uiUpdateReady.value = { version: payload?.version || payload?.uiVersion }
    })

    rpc.on<AppUpdateAvailablePayload>('app.updateAvailable', (payload) => {
      if (payload?.latestVersion) {
        appUpdateAvailable.value = payload
        appUpdateDismissed.value = false
      }
    })

    rpc.on<AppUpdateProgressPayload>('app.updateProgress', (payload) => {
      if (payload) {
        appUpdateProgress.value = payload
        if (payload.stage === 'error' && payload.error) {
          showToast(`更新下载失败：${payload.error}`)
        }
      }
    })

    rpc.on<ModelDownloadProgressPayload>('model.downloadProgress', (payload) => {
      if (!payload) return
      modelDownloadProgress.value = payload
      if (payload.stage === 'ready') {
        void loadModelStatuses()
        window.setTimeout(() => {
          if (modelDownloadProgress.value?.stage === 'ready') {
            modelDownloadProgress.value = null
          }
        }, 1800)
      } else if (payload.stage === 'error' && payload.error) {
        showToast(`模型下载失败：${payload.error}`)
      }
    })

    // Notify host UI hot-updater only from main workbench window (never quick-ask)
    if (!isQuickAskWindow()) {
      rpc.call('app.heartbeat', { timestamp: Date.now() }).catch(() => {
        // Non-fatal in dev or older host
      })
    }

    try {
      const settings = await rpc.call<Partial<AppSettings>>('app.getSettings')
      if (settings?.theme && THEME_OPTIONS.some((t) => t.id === settings.theme)) {
        applyTheme(settings.theme)
      } else {
        applyTheme('warm-jade')
      }
      if (settings?.apiBaseUrl) {
        apiBaseUrl.value = settings.apiBaseUrl
      }
      if (settings?.permissionMode) {
        permissionMode.value = settings.permissionMode
      }
    } catch {
      applyTheme('warm-jade')
    }
  }

  async function saveSettings(partial: Partial<AppSettings>): Promise<void> {
    const nextTheme = partial.theme ?? theme.value
    const nextApiBase = partial.apiBaseUrl ?? apiBaseUrl.value
    const nextPermissionMode = partial.permissionMode ?? permissionMode.value
    applyTheme(nextTheme)
    apiBaseUrl.value = nextApiBase
    permissionMode.value = nextPermissionMode
    await rpc.call('app.saveSettings', {
      theme: nextTheme,
      apiBaseUrl: nextApiBase,
      permissionMode: nextPermissionMode,
    })
  }

  function windowControl(action: 'minimize' | 'maximize' | 'restore' | 'close' | 'drag'): void {
    if (action === 'maximize' && isMaximized.value) {
      isMaximized.value = false
      void rpc.call('app.windowControl', { action: 'restore' }).catch(() => {})
      return
    }
    if (action === 'maximize') {
      isMaximized.value = true
    } else if (action === 'restore') {
      isMaximized.value = false
    }
    void rpc.call('app.windowControl', { action }).catch(() => {})
  }

  function openContextMenu(x: number, y: number, items: ContextMenuItem[]): void {
    const menuWidth = 196
    const menuHeight = items.length * 36 + 16
    const clampedX = Math.min(x, Math.max(8, window.innerWidth - menuWidth - 8))
    const clampedY = Math.min(y, Math.max(8, window.innerHeight - menuHeight - 8))
    contextMenu.value = {
      visible: true,
      x: clampedX,
      y: clampedY,
      items,
    }
  }

  function closeContextMenu(): void {
    if (contextMenu.value.visible) {
      contextMenu.value = { ...contextMenu.value, visible: false }
    }
  }

  function loadUiZoom(): number {
    try {
      const raw = Number(localStorage.getItem('workfunny.uiZoom'))
      if (Number.isFinite(raw) && raw >= 0.8 && raw <= 1.4) {
        return Math.round(raw * 100) / 100
      }
    } catch {
      // ignore storage errors
    }
    return 1
  }

  function applyUiZoom(nextZoom: number, persist = true): void {
    const clamped = Math.round(Math.max(0.8, Math.min(1.4, nextZoom)) * 100) / 100
    uiZoom.value = clamped
    if (typeof document !== 'undefined') {
      ;(document.documentElement.style as unknown as Record<string, string>).zoom = clamped === 1 ? '' : String(clamped)
    }
    if (!persist) return
    try {
      localStorage.setItem('workfunny.uiZoom', String(clamped))
    } catch {
      // ignore storage errors
    }
  }

  function zoomIn(): void {
    applyUiZoom(uiZoom.value + 0.05)
  }

  function zoomOut(): void {
    applyUiZoom(uiZoom.value - 0.05)
  }

  function resetZoom(): void {
    applyUiZoom(1)
  }

  function toggleRightPanelExpanded(): void {
    if (rightPanelCollapsed.value) {
      rightPanelCollapsed.value = false
    }
    rightPanelExpanded.value = !rightPanelExpanded.value
  }

  function setRightPanelWidth(width: number, persist = true): void {
    const clamped = Math.max(260, Math.min(1200, Math.round(width)))
    if (rightPanelWidth.value !== clamped) {
      rightPanelWidth.value = clamped
    }
    if (!persist) return
    try {
      localStorage.setItem(RIGHT_PANEL_WIDTH_KEY, String(clamped))
    } catch {
      // ignore storage errors
    }
  }

  async function startAppUpdate(): Promise<void> {
    if (!appUpdateAvailable.value) return
    appUpdateProgress.value = {
      version: appUpdateAvailable.value.latestVersion,
      bytesDownloaded: 0,
      totalBytes: appUpdateAvailable.value.sizeBytes,
      percent: 0,
      stage: 'downloading',
    }
    try {
      await rpc.call('app.downloadUpdate', { autoInstall: true }, 600_000)
    } catch (err) {
      const msg = err instanceof Error ? err.message : '更新下载或校验失败'
      appUpdateProgress.value = {
        version: appUpdateAvailable.value.latestVersion,
        bytesDownloaded: 0,
        totalBytes: appUpdateAvailable.value.sizeBytes,
        percent: 0,
        stage: 'error',
        error: msg,
      }
      showToast(`更新失败：${msg}`)
    }
  }

  function dismissAppUpdate(): void {
    appUpdateDismissed.value = true
  }

  async function loadModelStatuses(): Promise<void> {
    try {
      const list = await rpc.call<ModelStatusInfo[]>('model.status')
      if (Array.isArray(list)) {
        modelStatuses.value = list
      }
    } catch {
      // ignore
    }
  }

  async function downloadModel(modelId: string): Promise<void> {
    try {
      await rpc.call('model.download', { modelId }, 600_000)
      await loadModelStatuses()
      showToast('离线模型已准备就绪')
    } catch (err) {
      showToast(err instanceof Error ? err.message : '模型下载失败')
    }
  }

  return {
    theme,
    apiBaseUrl,
    sidebarCollapsed,
    permissionMode,
    rightPanelCollapsed,
    rightPanelExpanded,
    rightPanelWidth,
    uiZoom,
    activeView,
    isMaximized,
    editorFocused,
    settingsModalOpen,
    authModalOpen,
    billingModalOpen,
    billingModalTab,
    openBillingModal,
    toastMessage,
    confirmDialog,
    uiUpdateReady,
    appUpdateAvailable,
    appUpdateProgress,
    appUpdateDismissed,
    modelStatuses,
    modelDownloadProgress,
    contextMenu,
    init,
    applyTheme,
    saveSettings,
    windowControl,
    showToast,
    pauseToast,
    resumeToast,
    dismissToast,
    requestConfirm,
    resolveConfirm,
    openContextMenu,
    closeContextMenu,
    setRightPanelWidth,
    toggleRightPanelExpanded,
    applyUiZoom,
    zoomIn,
    zoomOut,
    resetZoom,
    startAppUpdate,
    dismissAppUpdate,
    loadModelStatuses,
    downloadModel,
  }
})
