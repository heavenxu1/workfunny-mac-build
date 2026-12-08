<script setup lang="ts">
import { computed } from 'vue'
import { Copy, MessageSquarePlus, Minus, PanelLeft, Square, X } from 'lucide-vue-next'
import BrandMark from './BrandMark.vue'
import { useAppStore } from '@/stores/app'
import { useChatStore } from '@/stores/chat'

const appStore = useAppStore()
const chatStore = useChatStore()

const titleText = computed(() => chatStore.activeSession?.title || 'WorkFunny Desktop')

function handleQuickNewChat(): void {
  appStore.activeView = 'chat'
  void chatStore.createSession()
}

function supportsNativeAppRegion(): boolean {
  if (typeof window === 'undefined' || typeof CSS === 'undefined' || typeof CSS.supports !== 'function') {
    return false
  }
  const hasWebViewHost = Boolean((window as Window & { chrome?: { webview?: unknown } }).chrome?.webview)
  return (
    hasWebViewHost &&
    (CSS.supports('app-region', 'drag') || CSS.supports('-webkit-app-region', 'drag'))
  )
}

function onDragMouseDown(e: MouseEvent): void {
  if (e.button !== 0 || supportsNativeAppRegion()) return
  const target = e.target as HTMLElement | null
  if (target?.closest('button')) return
  appStore.windowControl('drag')
}

function onTitleBarDblClick(e: MouseEvent): void {
  if (supportsNativeAppRegion()) return
  const target = e.target as HTMLElement | null
  if (target?.closest('button')) return
  appStore.windowControl('maximize')
}
</script>

<template>
  <header class="titlebar" @mousedown="onDragMouseDown" @dblclick="onTitleBarDblClick">
    <div class="titlebar-left">
      <button
        type="button"
        class="icon-btn"
        :title="appStore.sidebarCollapsed ? '展开侧边栏' : '收起侧边栏'"
        @click="appStore.sidebarCollapsed = !appStore.sidebarCollapsed"
      >
        <PanelLeft :size="16" />
      </button>
      <button
        v-if="appStore.sidebarCollapsed"
        type="button"
        class="icon-btn"
        title="新建对话"
        @click="handleQuickNewChat"
      >
        <MessageSquarePlus :size="15" />
      </button>
      <div class="brand-pill">
        <BrandMark :size="16" variant="tile" class="brand-icon" />
        <span class="brand-name">WorkFunny</span>
      </div>
    </div>

    <div class="titlebar-center">
      <span class="session-title">{{ titleText }}</span>
    </div>

    <div class="titlebar-right">
      <div class="win-controls">
        <button type="button" class="win-btn" title="最小化" @click="appStore.windowControl('minimize')">
          <Minus :size="14" />
        </button>
        <button
          type="button"
          class="win-btn"
          :title="appStore.isMaximized ? '还原' : '最大化'"
          @click="appStore.windowControl('maximize')"
        >
          <Copy v-if="appStore.isMaximized" :size="12" />
          <Square v-else :size="12" />
        </button>
        <button type="button" class="win-btn win-close" title="关闭" @click="appStore.windowControl('close')">
          <X :size="15" />
        </button>
      </div>
    </div>
  </header>
</template>

<style scoped>
.titlebar {
  height: 40px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 0 6px 0 10px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-canvas);
  -webkit-app-region: drag;
  app-region: drag;
}

.titlebar button,
.win-controls {
  -webkit-app-region: no-drag;
  app-region: no-drag;
}

.titlebar-left,
.titlebar-right {
  display: flex;
  align-items: center;
  gap: 6px;
}

.titlebar-center {
  flex: 1;
  min-width: 0;
  display: flex;
  justify-content: center;
  padding: 0 12px;
}

.session-title {
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text-secondary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.brand-pill {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 3px 8px;
  border-radius: 7px;
}

.brand-icon {
  color: var(--accent);
}

.brand-name {
  font-size: 13px;
  font-weight: 600;
  letter-spacing: -0.01em;
}

.icon-btn {
  width: 28px;
  height: 28px;
  border-radius: 7px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
  transition: background 0.15s ease, color 0.15s ease;
}

.icon-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.win-controls {
  display: flex;
  align-items: center;
  margin-left: 4px;
}

.win-btn {
  width: 34px;
  height: 28px;
  border-radius: 6px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease;
}

.win-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.win-close:hover {
  background: var(--danger);
  color: #ffffff;
}
</style>
