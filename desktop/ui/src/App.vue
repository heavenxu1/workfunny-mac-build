<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, reactive, watch } from 'vue'
import { X } from 'lucide-vue-next'
import { rpc, SHORT_TIMEOUT_MS } from '@/bridge/rpc'
import type { ActiveViewId, OAuthCallbackEventPayload, StartupPathsEventPayload } from '@/bridge/types'
import { useContextKeyHotkeys } from '@/composables/useContextKeyHotkeys'
import TitleBar from '@/components/TitleBar.vue'
import LeftSidebar from '@/components/LeftSidebar.vue'
import ChatWorkspace from '@/components/ChatWorkspace.vue'
import SkillsExpertsView from '@/components/SkillsExpertsView.vue'
import McpMarketplaceView from '@/components/McpMarketplaceView.vue'
import AutomationMemoryView from '@/components/AutomationMemoryView.vue'
import RightPanel from '@/components/RightPanel.vue'
import AuthModal from '@/components/AuthModal.vue'
import BillingTransactionsModal from '@/components/BillingTransactionsModal.vue'
import SettingsModal from '@/components/SettingsModal.vue'
import ConfirmDialog from '@/components/ConfirmDialog.vue'
import ContextMenu from '@/components/ContextMenu.vue'
import ToolConfirmModal from '@/components/ToolConfirmModal.vue'
import AskUserQuestionModal from '@/components/AskUserQuestionModal.vue'
import BrowserHandoffBanner from '@/components/BrowserHandoffBanner.vue'
import SandboxEgressBanner from '@/components/SandboxEgressBanner.vue'
import { isQuickAskWindow, useAppStore } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'
import { useChatStore } from '@/stores/chat'
import { useWorkspaceStore } from '@/stores/workspace'
import { useExtensionsStore } from '@/stores/extensions'

const appStore = useAppStore()
const authStore = useAuthStore()
const chatStore = useChatStore()
const workspaceStore = useWorkspaceStore()
const extStore = useExtensionsStore()
const eventUnsubscribers: Array<() => void> = []

const visitedViews = reactive<Record<ActiveViewId, boolean>>({
  chat: true,
  'skills-experts': false,
  'mcp-market': false,
  'automation-memory': false,
})
const viewPaneRefs: Partial<Record<ActiveViewId, HTMLElement | null>> = {}

function setViewPaneRef(viewId: ActiveViewId, el: unknown): void {
  viewPaneRefs[viewId] = el instanceof HTMLElement ? el : null
}

watch(
  () => appStore.activeView,
  (view, prevView) => {
    visitedViews[view] = true
    if (prevView && prevView !== view) {
      void nextTick(() => {
        viewPaneRefs[view]?.focus({ preventScroll: true })
      })
    }
  },
  { immediate: true },
)

async function handleStartupPathsEvent(payload?: StartupPathsEventPayload): Promise<void> {
  const entries = payload?.entries
  const firstEntry = entries && entries.length > 0 ? entries[0] : null
  const rawPath = firstEntry?.path ?? payload?.paths?.[0]
  if (!rawPath) return

  const workspaceDir = firstEntry?.isFile ? firstEntry.parentDirectory : rawPath
  try {
    if (workspaceDir) {
      await rpc.call('fs.openWorkspace', { path: workspaceDir })
      await workspaceStore.loadWorkspaces()
    }
    if (firstEntry?.isFile) {
      appStore.activeView = 'chat'
      await workspaceStore.openFileTab({
        name: firstEntry.name || rawPath.split(/[\\/]/).pop() || rawPath,
        path: firstEntry.path,
        relativePath: firstEntry.name || rawPath,
      })
    }
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '打开启动路径失败')
  }
}

function handleOAuthCallbackEvent(payload?: OAuthCallbackEventPayload): void {
  if (!payload?.isAccepted) return
  void authStore.init()
  window.dispatchEvent(new CustomEvent('workfunny:oauth-callback', { detail: payload }))
  appStore.showToast('账号授权回调已接收')
}

const hotkeys = useContextKeyHotkeys({
  includeReloadGuard: true,
})

hotkeys.registerBinding({
  id: 'workbench.zoomIn.eq',
  combo: 'mod+=',
  allowInEditor: true,
  allowInTerminal: true,
  preventDefault: true,
  handler: () => {
    appStore.zoomIn()
    return true
  },
})

hotkeys.registerBinding({
  id: 'workbench.zoomIn.plus',
  combo: 'mod++',
  allowInEditor: true,
  allowInTerminal: true,
  preventDefault: true,
  handler: () => {
    appStore.zoomIn()
    return true
  },
})

hotkeys.registerBinding({
  id: 'workbench.zoomOut',
  combo: 'mod+-',
  allowInEditor: true,
  allowInTerminal: true,
  preventDefault: true,
  handler: () => {
    appStore.zoomOut()
    return true
  },
})

hotkeys.registerBinding({
  id: 'workbench.zoomReset',
  combo: 'mod+0',
  allowInEditor: true,
  allowInTerminal: true,
  preventDefault: true,
  handler: () => {
    appStore.resetZoom()
    return true
  },
})

hotkeys.registerBinding({
  id: 'workbench.escapeOverlay',
  combo: 'escape',
  yieldToEditor: true,
  allowInEditor: false,
  preventDefault: false,
  handler: () => {
    if (appStore.contextMenu.visible) {
      appStore.closeContextMenu()
      return true
    }
    if (appStore.confirmDialog.open) {
      appStore.resolveConfirm(false)
      return true
    }
    if (appStore.billingModalOpen) {
      appStore.billingModalOpen = false
      return true
    }
    if (appStore.settingsModalOpen) {
      appStore.settingsModalOpen = false
      return true
    }
    if (appStore.authModalOpen) {
      appStore.authModalOpen = false
      return true
    }
    return false
  },
})

watch(
  () => appStore.editorFocused,
  (focused) => {
    hotkeys.setContextKey('editorFocused', focused)
  },
  { immediate: true },
)

function handleGlobalContextMenu(e: MouseEvent): void {
  const target = e.target as HTMLElement | null
  // Allow native input/textarea edit menu only if user is inside an input/textarea, otherwise suppress browser menu
  if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA')) {
    return
  }
  e.preventDefault()
}

function handleGlobalWheel(e: WheelEvent): void {
  if (e.ctrlKey || e.metaKey) {
    const insideMonaco = e.target instanceof HTMLElement && Boolean(e.target.closest('.monaco-editor'))
    if (!insideMonaco) {
      e.preventDefault()
      if (e.deltaY < 0) {
        appStore.zoomIn()
      } else if (e.deltaY > 0) {
        appStore.zoomOut()
      }
    }
  }
}

function handleGlobalClick(): void {
  appStore.closeContextMenu()
}

async function reloadApp(): Promise<void> {
  if (rpc.isWebView) {
    try {
      await rpc.call('app.applyUiUpdate')
      return
    } catch {
      // Fallback if host does not support app.applyUiUpdate
    }
  }
  window.location.reload()
}

onMounted(async () => {
  appStore.applyUiZoom(appStore.uiZoom, false)
  window.addEventListener('contextmenu', handleGlobalContextMenu)
  window.addEventListener('wheel', handleGlobalWheel, { passive: false })
  window.addEventListener('click', handleGlobalClick)

  if (!isQuickAskWindow()) {
    void rpc.call('app.heartbeat', { windowKind: 'main', timestamp: Date.now() }, SHORT_TIMEOUT_MS).catch(() => {})
    eventUnsubscribers.push(
      rpc.on<{ sessionId?: string }>('quickAsk.openSession', (p) => {
        if (p?.sessionId) {
          appStore.activeView = 'chat'
          void chatStore.selectSession(p.sessionId)
        }
      }),
      rpc.on<{ sessionId?: string }>('quickAsk.focusApproval', (p) => {
        if (p?.sessionId) {
          appStore.activeView = 'chat'
          void chatStore.selectSession(p.sessionId)
        }
      }),
      rpc.on<StartupPathsEventPayload>('app.startupPaths', (p) => {
        void handleStartupPathsEvent(p)
      }),
      rpc.on<OAuthCallbackEventPayload>('auth.oauthCallback', (p) => {
        handleOAuthCallbackEvent(p)
      }),
    )
  }

  await appStore.init()
  chatStore.permissionMode = appStore.permissionMode
  await authStore.init()
  await Promise.allSettled([workspaceStore.loadWorkspaces(), chatStore.loadSessions(), extStore.loadSkills(), extStore.loadQuickCommands()])
})

onUnmounted(() => {
  while (eventUnsubscribers.length > 0) {
    eventUnsubscribers.pop()?.()
  }
  window.removeEventListener('contextmenu', handleGlobalContextMenu)
  window.removeEventListener('wheel', handleGlobalWheel)
  window.removeEventListener('click', handleGlobalClick)
})
</script>

<template>
  <div class="app-shell">
    <TitleBar />
    <div class="shell-body">
      <LeftSidebar />
      <div
        :ref="(el) => setViewPaneRef('chat', el)"
        class="spa-view"
        :class="{ inactive: appStore.activeView !== 'chat' || (appStore.rightPanelExpanded && !appStore.rightPanelCollapsed) }"
        :aria-hidden="appStore.activeView !== 'chat' ? 'true' : 'false'"
        :inert="appStore.activeView !== 'chat' ? true : undefined"
        tabindex="-1"
      >
        <ChatWorkspace />
      </div>
      <div
        v-if="visitedViews['skills-experts']"
        :ref="(el) => setViewPaneRef('skills-experts', el)"
        class="spa-view"
        :class="{ inactive: appStore.activeView !== 'skills-experts' }"
        :aria-hidden="appStore.activeView !== 'skills-experts' ? 'true' : 'false'"
        :inert="appStore.activeView !== 'skills-experts' ? true : undefined"
        tabindex="-1"
      >
        <SkillsExpertsView />
      </div>
      <div
        v-if="visitedViews['mcp-market']"
        :ref="(el) => setViewPaneRef('mcp-market', el)"
        class="spa-view"
        :class="{ inactive: appStore.activeView !== 'mcp-market' }"
        :aria-hidden="appStore.activeView !== 'mcp-market' ? 'true' : 'false'"
        :inert="appStore.activeView !== 'mcp-market' ? true : undefined"
        tabindex="-1"
      >
        <McpMarketplaceView />
      </div>
      <div
        v-if="visitedViews['automation-memory']"
        :ref="(el) => setViewPaneRef('automation-memory', el)"
        class="spa-view"
        :class="{ inactive: appStore.activeView !== 'automation-memory' }"
        :aria-hidden="appStore.activeView !== 'automation-memory' ? 'true' : 'false'"
        :inert="appStore.activeView !== 'automation-memory' ? true : undefined"
        tabindex="-1"
      >
        <AutomationMemoryView />
      </div>
      <RightPanel />
    </div>

    <AuthModal />
    <BillingTransactionsModal />
    <SettingsModal />
    <ConfirmDialog />
    <ToolConfirmModal />
    <AskUserQuestionModal />
    <BrowserHandoffBanner />
    <SandboxEgressBanner />
    <ContextMenu />

    <Transition name="spring-pop">
      <div
        v-if="appStore.appUpdateAvailable && !appStore.appUpdateDismissed"
        class="app-update-banner liquid-glass"
      >
        <div class="upd-info">
          <span class="upd-badge">发现新版 v{{ appStore.appUpdateAvailable.latestVersion }}</span>
          <span class="upd-meta">
            当前 v{{ appStore.appUpdateAvailable.currentVersion }}
            <template v-if="appStore.appUpdateAvailable.sizeBytes > 0">
              · {{ (appStore.appUpdateAvailable.sizeBytes / (1024 * 1024)).toFixed(1) }} MB
            </template>
          </span>
        </div>

        <div v-if="appStore.appUpdateProgress && appStore.appUpdateProgress.stage !== 'error'" class="upd-progress-wrap">
          <div class="upd-progress-bar">
            <div class="upd-progress-fill" :style="{ width: `${appStore.appUpdateProgress.percent}%` }" />
          </div>
          <span class="upd-pct">
            {{
              appStore.appUpdateProgress.stage === 'verifying'
                ? '校验 SHA-512…'
                : appStore.appUpdateProgress.stage === 'ready'
                  ? '即将安装…'
                  : `${appStore.appUpdateProgress.percent.toFixed(0)}%`
            }}
          </span>
        </div>

        <div v-else class="upd-actions">
          <button type="button" class="upd-btn primary" @click="appStore.startAppUpdate()">立即更新</button>
          <button type="button" class="upd-btn ghost" @click="appStore.dismissAppUpdate()">稍后</button>
        </div>
      </div>
    </Transition>

    <Transition name="spring-pop">
      <button
        v-if="appStore.uiUpdateReady"
        type="button"
        class="update-pill liquid-glass"
        @click="reloadApp"
      >
        新界面版本{{ appStore.uiUpdateReady.version ? ` (${appStore.uiUpdateReady.version})` : '' }}已就绪 · 点击立即刷新
      </button>
    </Transition>

    <Transition name="spring-pop">
      <div v-if="chatStore.untrustedHooksPrompt" class="app-update-banner liquid-glass">
        <div class="upd-info">
          <span class="upd-badge">工作区 Hooks 安全提示</span>
          <span class="upd-meta selectable-text">
            {{ chatStore.untrustedHooksPrompt.hooksFilePath }} · SHA-256: {{ (chatStore.untrustedHooksPrompt.sha256Hash || '').slice(0, 16) }}…
          </span>
        </div>
        <div class="upd-actions">
          <button type="button" class="upd-btn primary" @click="chatStore.trustWorkspaceHooks()">信任此工作区 Hooks</button>
          <button type="button" class="upd-btn ghost" @click="chatStore.dismissUntrustedHooks()">暂不信任</button>
        </div>
      </div>
    </Transition>

    <div role="region" aria-label="系统通知" class="toast-region">
      <p class="sr-only">状态通知</p>
      <div aria-live="polite" class="sr-only">{{ appStore.toastMessage || '' }}</div>
      <Transition name="spring-pop">
        <div
          v-if="appStore.toastMessage && !appStore.confirmDialog.open"
          class="toast liquid-glass"
          @mouseenter="appStore.pauseToast()"
          @mouseleave="appStore.resumeToast()"
          @focusin="appStore.pauseToast()"
          @focusout="appStore.resumeToast()"
        >
          <span class="toast-text">{{ appStore.toastMessage }}</span>
          <button
            type="button"
            class="toast-close-btn"
            aria-label="关闭提示"
            title="关闭提示"
            @click="appStore.dismissToast()"
          >
            <X :size="13" />
          </button>
        </div>
      </Transition>
    </div>
  </div>
</template>

<style scoped>
.app-shell {
  width: 100vw;
  height: 100vh;
  display: flex;
  flex-direction: column;
  overflow: hidden;
  background: var(--bg-canvas);
}

.shell-body {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
  overflow: hidden;
}

.spa-view {
  flex: 1;
  min-width: 0;
  height: 100%;
  display: flex;
  outline: none;
  content-visibility: visible;
}

@media (prefers-reduced-motion: no-preference) {
  .spa-view:not(.inactive) {
    animation: spaViewReveal 130ms ease-out both;
  }
}

@keyframes spaViewReveal {
  from {
    opacity: 0.01;
  }
  to {
    opacity: 1;
  }
}

.spa-view.inactive {
  content-visibility: hidden;
  position: absolute;
  width: 0;
  height: 0;
  overflow: hidden;
  pointer-events: none;
}

@supports not (content-visibility: hidden) {
  .spa-view.inactive {
    display: none;
  }
}

.toast {
  position: fixed;
  top: 52px;
  left: 50%;
  transform: translateX(-50%);
  display: inline-flex;
  align-items: center;
  gap: 8px;
  max-width: min(520px, calc(100vw - 32px));
  padding: 8px 10px 8px 15px;
  border-radius: 999px;
  font-size: 12.5px;
  font-weight: 500;
  z-index: 120;
}

.toast-text {
  line-height: 1.4;
}

.toast-close-btn {
  width: 22px;
  height: 22px;
  border-radius: 999px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  color: var(--text-muted);
}

.toast-close-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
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

.update-pill {
  position: fixed;
  top: 50px;
  right: 20px;
  padding: 7px 14px;
  border-radius: 999px;
  font-size: 12px;
  font-weight: 600;
  color: var(--accent);
  z-index: 115;
}

.app-update-banner {
  position: fixed;
  top: 50px;
  left: 50%;
  transform: translateX(-50%);
  display: flex;
  align-items: center;
  gap: 14px;
  padding: 8px 14px;
  border-radius: 14px;
  z-index: 116;
  max-width: calc(100vw - 40px);
}

.upd-info {
  display: flex;
  align-items: center;
  gap: 8px;
}

.upd-badge {
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
}

.upd-meta {
  font-size: 12px;
  color: var(--text-secondary);
}

.upd-progress-wrap {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 160px;
}

.upd-progress-bar {
  flex: 1;
  height: 6px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  overflow: hidden;
}

.upd-progress-fill {
  height: 100%;
  background: var(--accent);
  transition: width 0.15s ease;
}

.upd-pct {
  font-size: 11.5px;
  color: var(--text-secondary);
  white-space: nowrap;
}

.upd-actions {
  display: flex;
  align-items: center;
  gap: 6px;
}

.upd-btn {
  padding: 4px 10px;
  border-radius: 8px;
  font-size: 12px;
  font-weight: 500;
}

.upd-btn.primary {
  background: var(--accent);
  color: var(--text-on-accent);
}

.upd-btn.ghost {
  color: var(--text-secondary);
}

.upd-btn.ghost:hover {
  background: var(--bg-surface-hover);
}
</style>
