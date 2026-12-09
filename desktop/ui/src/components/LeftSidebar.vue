<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import {
  CalendarCheck2,
  ChevronRight,
  Clock,
  Coins,
  Folder,
  FolderClock,
  FolderOpen,
  LogIn,
  MessageSquare,
  MessageSquarePlus,
  MoreHorizontal,
  Pencil,
  Pin,
  Plug,
  Plus,
  Search,
  Settings,
  Sparkles,
  Ticket,
  Trash2,
  X,
} from 'lucide-vue-next'
import { useAppStore } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'
import { useChatStore } from '@/stores/chat'
import { useWorkspaceStore } from '@/stores/workspace'
import { groupSessionsByWorkspace, type SessionGroup } from '@/utils/sessionGroups'
import type { ChatSession } from '@/bridge/types'

const appStore = useAppStore()
const authStore = useAuthStore()
const chatStore = useChatStore()
const workspaceStore = useWorkspaceStore()

const collapsedGroupKeys = ref<Set<string>>(new Set())
const sessionSearchQuery = ref('')
const editingSessionId = ref<string | null>(null)
const renameDraft = ref('')
const renameInputRef = ref<HTMLInputElement | HTMLInputElement[] | null>(null)

const filteredSessions = computed(() => {
  const q = sessionSearchQuery.value.trim().toLowerCase()
  if (!q) return chatStore.sessions
  return chatStore.sessions.filter((s) => s.title.toLowerCase().includes(q))
})

const PINNED_WORKSPACES_KEY = 'wf.pinnedWorkspaces'

function loadPinnedWorkspaceIds(): Set<string> {
  try {
    const raw = localStorage.getItem(PINNED_WORKSPACES_KEY)
    if (!raw) return new Set()
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? new Set(parsed.filter((x): x is string => typeof x === 'string')) : new Set()
  } catch {
    return new Set()
  }
}

const pinnedWorkspaceIds = ref<Set<string>>(loadPinnedWorkspaceIds())

function isWorkspacePinned(workspaceId: string | null | undefined): boolean {
  return Boolean(workspaceId && pinnedWorkspaceIds.value.has(workspaceId))
}

function togglePinWorkspace(workspaceId: string): void {
  const next = new Set(pinnedWorkspaceIds.value)
  if (next.has(workspaceId)) {
    next.delete(workspaceId)
    appStore.showToast('已取消置顶项目')
  } else {
    next.add(workspaceId)
    appStore.showToast('已置顶项目')
  }
  pinnedWorkspaceIds.value = next
  try {
    localStorage.setItem(PINNED_WORKSPACES_KEY, JSON.stringify([...next]))
  } catch {
    // ignore storage quota errors
  }
}

const sessionGroups = computed(() => {
  const groups = groupSessionsByWorkspace(
    filteredSessions.value,
    workspaceStore.workspaces,
    workspaceStore.activeWorkspace?.id ?? null,
  ).filter((g) => (sessionSearchQuery.value.trim() ? g.sessions.length > 0 : true))

  return [...groups].sort((a, b) => {
    const aPinned = !a.isTemporary && isWorkspacePinned(a.workspaceId) ? 1 : 0
    const bPinned = !b.isTemporary && isWorkspacePinned(b.workspaceId) ? 1 : 0
    return bPinned - aPinned
  })
})

function vtSessionName(id: string): string {
  return `wf-sess-${id.replace(/[^a-zA-Z0-9_-]/g, '_')}`
}

function runWithViewTransition(fn: () => void): void {
  const doc = typeof document !== 'undefined' ? (document as Document & { startViewTransition?: (cb: () => void) => unknown }) : null
  const reduced =
    typeof window !== 'undefined' &&
    Boolean(window.matchMedia?.('(prefers-reduced-motion: reduce)').matches)
  if (doc && typeof doc.startViewTransition === 'function' && !reduced) {
    doc.startViewTransition(fn)
  } else {
    fn()
  }
}

function isGroupCollapsed(key: string): boolean {
  if (sessionSearchQuery.value.trim()) return false
  return collapsedGroupKeys.value.has(key)
}

function toggleGroup(key: string): void {
  const next = new Set(collapsedGroupKeys.value)
  if (next.has(key)) {
    next.delete(key)
  } else {
    next.add(key)
  }
  collapsedGroupKeys.value = next
}

function expandGroup(key: string): void {
  if (!collapsedGroupKeys.value.has(key)) return
  const next = new Set(collapsedGroupKeys.value)
  next.delete(key)
  collapsedGroupKeys.value = next
}

watch(
  () => chatStore.activeSessionId,
  (sid) => {
    if (!sid) return
    const owner = sessionGroups.value.find((g) => g.sessions.some((s) => s.id === sid))
    if (owner) expandGroup(owner.key)
  },
)

async function openSession(session: ChatSession): Promise<void> {
  if (editingSessionId.value === session.id) return
  appStore.activeView = 'chat'
  await chatStore.selectSession(session.id)
  if (chatStore.activeSessionId !== session.id) return
  if (session.sessionKind === 'temporary' || !session.workspaceId) {
    if (workspaceStore.openTabs.length === 0) {
      appStore.rightPanelCollapsed = true
    }
    return
  }
  if (
    session.workspaceId !== workspaceStore.activeWorkspace?.id &&
    workspaceStore.workspaces.some((w) => w.id === session.workspaceId)
  ) {
    await workspaceStore.switchWorkspace(session.workspaceId)
  }
}

async function createQuickTemporarySession(): Promise<void> {
  appStore.activeView = 'chat'
  workspaceStore.clearActiveWorkspace?.(true)
  expandGroup('temp')
  await chatStore.createSession('新对话', undefined, { temporary: true })
}

async function createSessionInGroup(group: SessionGroup): Promise<void> {
  appStore.activeView = 'chat'
  expandGroup(group.key)
  if (!group.isTemporary && group.workspaceId) {
    if (group.workspaceId !== workspaceStore.activeWorkspace?.id) {
      await workspaceStore.switchWorkspace(group.workspaceId)
    }
    await chatStore.createSession('新对话', undefined, { workspaceId: group.workspaceId })
  } else {
    await chatStore.createSession('新对话', undefined, { temporary: true })
  }
}

function startRenameSession(session: ChatSession): void {
  editingSessionId.value = session.id
  renameDraft.value = session.title
  void nextTick(() => {
    const raw = renameInputRef.value
    const inputEl = Array.isArray(raw) ? raw[0] : raw
    inputEl?.focus()
    inputEl?.select()
  })
}

function cancelRename(): void {
  editingSessionId.value = null
  renameDraft.value = ''
}

let lastRenameCompositionEndAt: number | null = null

function onRenameCompositionEnd(e: CompositionEvent): void {
  lastRenameCompositionEndAt = e.timeStamp
}

function onRenameKeyDownEnter(e: KeyboardEvent, session: ChatSession): void {
  e.preventDefault()
  if (e.isComposing || e.keyCode === 229) return
  if (lastRenameCompositionEndAt !== null && Math.abs(e.timeStamp - lastRenameCompositionEndAt) < 50) {
    return
  }
  void commitRename(session)
}

async function commitRename(session: ChatSession): Promise<void> {
  if (editingSessionId.value !== session.id) return
  const nextTitle = renameDraft.value.trim()
  editingSessionId.value = null
  if (!nextTitle || nextTitle === session.title) return
  await chatStore.renameSession(session.id, nextTitle)
}

async function confirmDeleteSession(session: ChatSession): Promise<void> {
  const streaming = chatStore.isSessionStreaming(session.id)
  const ok = await appStore.requestConfirm({
    title: '删除这条对话记录？',
    message: streaming
      ? `对话「${session.title}」正在生成回复，确认删除将立即终止生成并永久移除该聊天记录。`
      : `确认删除对话「${session.title}」吗？删除后聊天记录与执行轨迹将无法恢复。`,
    confirmText: '确认删除',
    cancelText: '保留对话',
    danger: true,
  })
  if (!ok) return
  runWithViewTransition(() => {
    void chatStore.deleteSession(session.id)
  })
}

function onSessionContextMenu(e: MouseEvent, session: ChatSession): void {
  e.preventDefault()
  e.stopPropagation()
  appStore.openContextMenu(e.clientX, e.clientY, [
    {
      id: 'open',
      label: '打开对话',
      action: () => void openSession(session),
    },
    {
      id: 'rename',
      label: '重命名对话',
      action: () => startRenameSession(session),
    },
    {
      id: 'delete',
      label: '删除对话…',
      danger: true,
      action: () => void confirmDeleteSession(session),
    },
  ])
}

async function copyProjectName(label: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(label)
    appStore.showToast(`已复制项目名称「${label}」`)
  } catch {
    appStore.showToast('复制失败，请手动复制')
  }
}

async function openProjectSettings(group: SessionGroup): Promise<void> {
  if (group.workspaceId && group.workspaceId !== workspaceStore.activeWorkspace?.id) {
    await workspaceStore.switchWorkspace(group.workspaceId)
  }
  appStore.settingsModalOpen = true
}

async function confirmDeleteProject(group: SessionGroup): Promise<void> {
  const wsId = group.workspaceId
  if (!wsId) return
  const ok = await appStore.requestConfirm({
    title: '移除项目',
    message: `确定从项目列表中移除「${group.label}」吗？磁盘上的本地文件夹不会被删除。`,
    confirmText: '移除项目',
    danger: true,
  })
  if (!ok) return
  const deleted = await workspaceStore.deleteWorkspace(wsId)
  if (deleted) {
    if (pinnedWorkspaceIds.value.has(wsId)) {
      const next = new Set(pinnedWorkspaceIds.value)
      next.delete(wsId)
      pinnedWorkspaceIds.value = next
    }
    await chatStore.loadSessions()
    appStore.showToast(`已移除项目「${group.label}」`)
  }
}

function openGroupContextMenuAt(x: number, y: number, group: SessionGroup): void {
  if (group.isTemporary || !group.workspaceId) return
  const wsId = group.workspaceId
  const pinned = isWorkspacePinned(wsId)
  appStore.openContextMenu(x, y, [
    {
      id: 'pin-project',
      label: pinned ? '取消置顶项目' : '置顶项目',
      action: () => togglePinWorkspace(wsId),
    },
    {
      id: 'copy-project-name',
      label: '复制项目名称',
      action: () => void copyProjectName(group.label),
    },
    {
      id: 'project-settings',
      label: '项目设置',
      action: () => void openProjectSettings(group),
    },
    {
      id: 'reveal-project',
      label: '在文件资源管理器中显示',
      action: () => void workspaceStore.revealWorkspace(wsId),
    },
    {
      id: 'delete-project',
      label: '移除项目…',
      danger: true,
      action: () => void confirmDeleteProject(group),
    },
  ])
}

function onGroupContextMenu(e: MouseEvent, group: SessionGroup): void {
  if (group.isTemporary || !group.workspaceId) return
  e.preventDefault()
  e.stopPropagation()
  openGroupContextMenuAt(e.clientX, e.clientY, group)
}

function openGroupMoreMenu(e: MouseEvent, group: SessionGroup): void {
  if (group.isTemporary || !group.workspaceId) return
  e.stopPropagation()
  const rect = (e.currentTarget as HTMLElement).getBoundingClientRect()
  openGroupContextMenuAt(rect.right + 4, rect.bottom + 2, group)
}
</script>

<template>
  <aside class="sidebar" :class="{ collapsed: appStore.sidebarCollapsed }">
    <div class="sidebar-inner">
    <div class="sidebar-top">
      <div class="new-chat-row">
        <button
          type="button"
          class="new-chat-btn"
          @click="
            appStore.activeView = 'chat';
            chatStore.createSession()
          "
        >
          <MessageSquarePlus :size="15" />
          <span>{{ workspaceStore.activeWorkspace ? '新建对话' : '新建临时对话' }}</span>
        </button>
        <button
          v-if="workspaceStore.activeWorkspace"
          type="button"
          class="new-temp-btn"
          title="新建临时会话（无需绑定工作区目录）"
          @click="createQuickTemporarySession"
        >
          <FolderClock :size="14" />
          <span>临时</span>
        </button>
      </div>

      <div v-if="chatStore.sessions.length > 2" class="session-search">
        <Search :size="12" class="session-search-icon" />
        <input
          v-model="sessionSearchQuery"
          type="text"
          placeholder="搜索历史对话…"
          aria-label="搜索历史对话"
        />
        <button
          v-if="sessionSearchQuery"
          type="button"
          class="session-search-clear"
          aria-label="清空搜索"
          @click="sessionSearchQuery = ''"
        >
          <X :size="11" />
        </button>
      </div>
    </div>

    <div class="session-list">
      <div v-if="sessionGroups.length === 0" class="empty-sessions">
        {{ sessionSearchQuery.trim() ? '未找到匹配的对话' : '暂无历史对话' }}
      </div>
      <section
        v-for="group in sessionGroups"
        :key="group.key"
        class="session-group"
        :class="{ temp: group.isTemporary, active: group.isActiveWorkspace }"
      >
        <div class="group-header-row" @contextmenu="onGroupContextMenu($event, group)">
          <button
            type="button"
            class="group-toggle"
            :aria-expanded="!isGroupCollapsed(group.key)"
            :title="group.path || '未绑定项目目录的临时对话'"
            @click="toggleGroup(group.key)"
          >
            <ChevronRight
              :size="13"
              class="group-chevron"
              :class="{ open: !isGroupCollapsed(group.key) }"
            />
            <FolderClock v-if="group.isTemporary" :size="14" class="group-icon temp" />
            <FolderOpen v-else-if="group.isActiveWorkspace" :size="14" class="group-icon active" />
            <Folder v-else :size="14" class="group-icon" />
            <span class="group-name">{{ group.label }}</span>
            <Pin v-if="!group.isTemporary && isWorkspacePinned(group.workspaceId)" :size="11" class="group-pin-icon" title="已置顶" />
            <span class="group-count">{{ group.sessions.length }}</span>
          </button>
          <button
            v-if="!group.isTemporary && group.workspaceId"
            type="button"
            class="group-add-btn"
            title="项目操作菜单"
            @click.stop="openGroupMoreMenu($event, group)"
          >
            <MoreHorizontal :size="13" />
          </button>
          <button
            type="button"
            class="group-add-btn"
            :title="group.isTemporary ? '新建临时对话' : `在「${group.label}」新建对话`"
            @click.stop="createSessionInGroup(group)"
          >
            <Plus :size="13" />
          </button>
        </div>

        <div class="group-accordion" :class="{ open: !isGroupCollapsed(group.key) }">
          <div class="group-accordion-inner">
            <div class="group-sessions">
              <div v-if="group.sessions.length === 0" class="group-empty">暂无对话，点击右侧 + 新建</div>
              <div
                v-for="session in group.sessions"
                :key="session.id"
                role="button"
                tabindex="0"
                class="session-item"
                :class="{
                  active: session.id === chatStore.activeSessionId && appStore.activeView === 'chat',
                  editing: editingSessionId === session.id,
                }"
                :style="{ viewTransitionName: vtSessionName(session.id) } as any"
                @click="openSession(session)"
                @dblclick.stop="startRenameSession(session)"
                @keydown.enter.self.prevent="openSession(session)"
                @keydown.space.self.prevent="openSession(session)"
                @keydown.f2.self.prevent="startRenameSession(session)"
                @contextmenu="onSessionContextMenu($event, session)"
              >
                <span
                  v-if="chatStore.isSessionStreaming(session.id)"
                  class="session-live-dot"
                  title="正在后台生成中"
                />
                <MessageSquare v-else :size="13" class="session-icon" />

                <input
                  v-if="editingSessionId === session.id"
                  ref="renameInputRef"
                  v-model="renameDraft"
                  type="text"
                  class="session-rename-input"
                  maxlength="80"
                  aria-label="对话标题"
                  @click.stop
                  @compositionend="onRenameCompositionEnd"
                  @keydown.enter="onRenameKeyDownEnter($event, session)"
                  @keydown.esc.stop.prevent="cancelRename"
                  @blur="commitRename(session)"
                />
                <template v-else>
                  <span class="session-name" :title="session.title">{{ session.title }}</span>
                  <div class="session-actions">
                    <button
                      type="button"
                      class="session-act-btn"
                      title="重命名对话"
                      @click.stop="startRenameSession(session)"
                    >
                      <Pencil :size="11.5" />
                    </button>
                    <button
                      type="button"
                      class="session-act-btn danger"
                      title="删除对话"
                      @click.stop="confirmDeleteSession(session)"
                    >
                      <Trash2 :size="12" />
                    </button>
                  </div>
                </template>
              </div>
            </div>
          </div>
        </div>
      </section>
    </div>

    <!-- Bottom Navigation Menu -->
    <nav class="nav-tabs bottom-nav">
      <button
        type="button"
        class="nav-tab"
        :class="{ active: appStore.activeView === 'chat' }"
        @click="appStore.activeView = 'chat'"
      >
        <MessageSquare :size="14" />
        <span>对话工作台</span>
      </button>
      <button
        type="button"
        class="nav-tab"
        :class="{ active: appStore.activeView === 'skills-experts' }"
        @click="appStore.activeView = 'skills-experts'"
      >
        <Sparkles :size="14" />
        <span>技能与专家</span>
      </button>
      <button
        type="button"
        class="nav-tab"
        :class="{ active: appStore.activeView === 'mcp-market' }"
        @click="appStore.activeView = 'mcp-market'"
      >
        <Plug :size="14" />
        <span>MCP 与市场</span>
      </button>
      <button
        type="button"
        class="nav-tab"
        :class="{ active: appStore.activeView === 'automation-memory' }"
        @click="appStore.activeView = 'automation-memory'"
      >
        <Clock :size="14" />
        <span>自动化与记忆</span>
      </button>
    </nav>

    <!-- Bottom-left Account & Live Credits Dock -->
    <div class="credits-dock">
      <div v-if="authStore.isAuthenticated" class="account-card">
        <div class="account-row">
          <button
            type="button"
            class="account-profile-trigger"
            title="打开个人中心与偏好设置"
            @click="appStore.settingsModalOpen = true"
          >
            <div class="avatar">{{ (authStore.user?.displayName || authStore.user?.email || 'U').slice(0, 1).toUpperCase() }}</div>
            <div class="account-meta">
              <div class="account-name">{{ authStore.user?.displayName || authStore.user?.email }}</div>
              <div class="account-plan">{{ authStore.billing.planName || '个人版' }}</div>
            </div>
          </button>
          <button type="button" class="dock-icon-btn" title="个人中心与设置" @click="appStore.settingsModalOpen = true">
            <Settings :size="15" />
          </button>
        </div>

        <div class="credits-row">
          <button
            type="button"
            class="credits-value credits-trigger"
            title="查看积分账单与消费明细"
            @click="appStore.openBillingModal('history')"
          >
            <Coins :size="14" class="credits-icon" />
            <span>{{ authStore.billing.creditsBalance.toLocaleString() }}</span>
            <span class="credits-unit">积分</span>
          </button>
          <div class="dock-quick-btns">
            <button
              type="button"
              class="redeem-mini-btn"
              title="卡密激活兑换与充值"
              @click="appStore.openBillingModal('redeem')"
            >
              <Ticket :size="12" />
              <span>兑换</span>
            </button>
            <button
              type="button"
              class="checkin-btn"
              :disabled="authStore.billing.checkedInToday || authStore.checkinLoading"
              @click="authStore.checkin()"
            >
              <CalendarCheck2 :size="13" />
              <span>{{ authStore.billing.checkedInToday ? '已签' : '签到' }}</span>
            </button>
          </div>
        </div>
      </div>

      <div v-else class="guest-card">
        <button type="button" class="login-cta-btn" @click="appStore.authModalOpen = true">
          <LogIn :size="15" />
          <span>登录 / 注册账号</span>
        </button>
        <button type="button" class="dock-icon-btn" title="偏好设置" @click="appStore.settingsModalOpen = true">
          <Settings :size="15" />
        </button>
      </div>
    </div>
    </div>
  </aside>
</template>

<style scoped>
.sidebar {
  width: 256px;
  flex-shrink: 0;
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--bg-sidebar);
  border-right: 1px solid var(--border-subtle);
  transition:
    width 200ms cubic-bezier(0.2, 0, 0, 1),
    opacity 160ms ease-out,
    background-color var(--dur-base) var(--ease-out-expo),
    border-color var(--dur-base) var(--ease-out-expo);
  overflow: hidden;
  contain: layout paint style;
}

.sidebar-inner {
  width: 256px;
  min-width: 256px;
  height: 100%;
  display: flex;
  flex-direction: column;
  transition: transform 200ms cubic-bezier(0.2, 0, 0, 1);
}

.sidebar.collapsed {
  width: 0;
  border-right: none;
  opacity: 0;
  pointer-events: none;
}

.sidebar.collapsed .sidebar-inner {
  transform: translateX(-14px);
}

.sidebar-top {
  padding: 8px 12px 6px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.session-search {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 30px;
  padding: 0 9px;
  border-radius: 8px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  transition: border-color 0.15s ease, box-shadow 0.15s ease;
}

.session-search:focus-within {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-ring);
}

.session-search-icon {
  flex-shrink: 0;
  color: var(--text-muted);
}

.session-search input {
  flex: 1;
  min-width: 0;
  border: none;
  outline: none;
  background: transparent;
  font-size: 12px;
  color: var(--text-primary);
}

.session-search input::placeholder {
  color: var(--text-muted);
}

.session-search-clear {
  width: 18px;
  height: 18px;
  border-radius: 50%;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
}

.session-search-clear:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.nav-tabs {
  padding: 10px 10px 4px;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.nav-tab {
  width: 100%;
  padding: 7px 10px;
  border-radius: 9px;
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 13px;
  color: var(--text-secondary);
  text-align: left;
  transition: background 0.14s ease, color 0.14s ease;
}

.nav-tab:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.nav-tab.active {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.new-chat-row {
  display: flex;
  align-items: center;
  gap: 6px;
}

.new-chat-btn {
  flex: 1;
  min-width: 0;
  height: 36px;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  border-radius: 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-size: 13px;
  font-weight: 500;
  color: var(--text-primary);
  transition: background 0.15s ease, border-color 0.15s ease;
}

.new-chat-btn:hover {
  background: var(--bg-surface-hover);
  border-color: var(--border-strong);
}

.new-temp-btn {
  height: 36px;
  padding: 0 10px;
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  border-radius: 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
  transition: background 0.15s ease, border-color 0.15s ease, color 0.15s ease;
}

.new-temp-btn:hover {
  background: var(--accent-soft);
  border-color: var(--accent-ring);
  color: var(--accent);
}

.session-list {
  flex: 1;
  overflow-y: auto;
  padding: 4px 10px 10px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.empty-sessions {
  padding: 24px 12px;
  text-align: center;
  font-size: 12px;
  color: var(--text-muted);
}

.session-group {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.session-group.temp {
  padding-top: 4px;
  border-top: 1px dashed var(--border-subtle);
}

.group-header-row {
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 2px 2px;
  border-radius: 8px;
  transition: background 0.14s ease;
}

.group-header-row:hover {
  background: var(--bg-surface-hover);
}

.group-toggle {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 5px 6px;
  border-radius: 7px;
  text-align: left;
  color: var(--text-secondary);
}

.group-chevron {
  flex-shrink: 0;
  color: var(--text-muted);
  transition: transform 180ms var(--ease-out-expo, ease-out);
}

.group-chevron.open {
  transform: rotate(90deg);
}

.group-icon {
  flex-shrink: 0;
  color: var(--text-secondary);
}

.group-icon.active {
  color: var(--accent);
}

.group-icon.temp {
  color: var(--text-muted);
}

.group-name {
  flex: 1;
  min-width: 0;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.session-group.temp .group-name {
  color: var(--text-secondary);
}

.group-count {
  flex-shrink: 0;
  padding: 0 5px;
  min-width: 18px;
  height: 16px;
  border-radius: 999px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  font-size: 10.5px;
  line-height: 14px;
  text-align: center;
  color: var(--text-muted);
}

.group-add-btn {
  flex-shrink: 0;
  width: 24px;
  height: 24px;
  border-radius: 6px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  opacity: 0.55;
  transition: opacity 0.14s ease, color 0.14s ease, background 0.14s ease;
}

.group-header-row:hover .group-add-btn,
.session-group.active .group-add-btn {
  opacity: 1;
}

.group-add-btn:hover {
  color: var(--accent);
  background: var(--accent-soft);
}

.group-pin-icon {
  flex-shrink: 0;
  color: var(--accent);
  opacity: 0.85;
}

.group-accordion {
  display: grid;
  grid-template-rows: 0fr;
  visibility: hidden;
  transition:
    grid-template-rows 200ms var(--ease-out-expo),
    visibility 0s linear 200ms;
}

.group-accordion.open {
  grid-template-rows: 1fr;
  visibility: visible;
  transition:
    grid-template-rows 200ms var(--ease-out-expo),
    visibility 0s linear 0s;
}

.group-accordion-inner {
  min-height: 0;
  overflow: hidden;
}

.group-sessions {
  display: flex;
  flex-direction: column;
  gap: 2px;
  margin-left: 11px;
  padding-left: 8px;
  border-left: 1px solid var(--border-subtle);
}

.group-empty {
  padding: 6px 8px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.session-item {
  view-transition-class: vt-session-item;
  display: flex;
  align-items: center;
  gap: 7px;
  padding: 6px 7px 6px 8px;
  border-radius: 8px;
  cursor: pointer;
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease;
}

.session-item:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.session-item.active {
  background: var(--bg-surface-active);
  color: var(--text-primary);
  font-weight: 500;
}

.session-item.editing {
  background: var(--bg-surface);
  box-shadow: 0 0 0 1.5px var(--accent);
}

.session-icon {
  flex-shrink: 0;
  opacity: 0.75;
}

.session-live-dot {
  width: 8px;
  height: 8px;
  margin: 0 2.5px;
  border-radius: 50%;
  background: var(--accent);
  flex-shrink: 0;
}

@media (prefers-reduced-motion: no-preference) {
  .session-live-dot {
    box-shadow: 0 0 0 0 var(--accent-ring);
    animation: liveSessionPulse 1.5s ease-out infinite;
  }
}

@keyframes liveSessionPulse {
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

.session-name {
  flex: 1;
  min-width: 0;
  font-size: 13px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.session-rename-input {
  flex: 1;
  min-width: 0;
  height: 22px;
  padding: 0 5px;
  border-radius: 5px;
  border: none;
  outline: none;
  background: transparent;
  font-size: 12.5px;
  color: var(--text-primary);
}

.session-actions {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  opacity: 0;
  pointer-events: none;
  transition: opacity 0.14s ease;
}

.session-item:hover .session-actions,
.session-item:focus-within .session-actions {
  opacity: 1;
  pointer-events: auto;
}

.session-act-btn {
  width: 22px;
  height: 22px;
  border-radius: 5px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  transition: color 0.14s ease, background 0.14s ease;
}

.session-act-btn:hover {
  color: var(--text-primary);
  background: var(--bg-surface);
}

.session-act-btn.danger:hover {
  color: var(--danger);
  background: var(--danger-soft);
}

.credits-dock {
  padding: 10px 12px 12px;
  border-top: 1px solid var(--border-subtle);
}

.account-card {
  display: flex;
  flex-direction: column;
  gap: 10px;
  padding: 10px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.account-row {
  display: flex;
  align-items: center;
  gap: 6px;
}

.account-profile-trigger {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 2px 4px;
  margin: -2px -4px;
  border-radius: 8px;
  text-align: left;
  transition: background 0.14s ease;
}

.account-profile-trigger:hover {
  background: var(--bg-surface-hover);
}

.avatar {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 13px;
  font-weight: 600;
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.account-meta {
  flex: 1;
  min-width: 0;
}

.account-name {
  font-size: 12.5px;
  font-weight: 600;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.account-plan {
  font-size: 11px;
  color: var(--text-muted);
}

.credits-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding-top: 6px;
  border-top: 1px solid var(--border-subtle);
}

.credits-value {
  display: flex;
  align-items: center;
  gap: 5px;
  font-size: 13px;
  font-weight: 600;
}

.credits-trigger {
  padding: 3px 6px;
  margin-left: -6px;
  border-radius: 7px;
  color: var(--text-primary);
  transition: background 0.14s ease;
}

.credits-trigger:hover {
  background: var(--bg-surface-hover);
}

.credits-icon {
  color: var(--accent);
}

.credits-unit {
  font-size: 11px;
  font-weight: 400;
  color: var(--text-muted);
}

.dock-quick-btns {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  flex-shrink: 0;
}

.redeem-mini-btn {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  padding: 4px 7px;
  border-radius: 7px;
  font-size: 11.5px;
  font-weight: 500;
  background: var(--bg-canvas);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease, border-color 0.14s ease;
}

.redeem-mini-btn:hover {
  background: var(--accent-soft);
  border-color: var(--accent);
  color: var(--accent);
}

.checkin-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 4px 9px;
  border-radius: 7px;
  font-size: 11.5px;
  font-weight: 500;
  background: var(--accent-soft);
  color: var(--accent);
  transition: background 0.15s ease, opacity 0.15s ease;
}

.checkin-btn:hover:not(:disabled) {
  background: var(--accent);
  color: var(--text-on-accent);
}

.checkin-btn:disabled {
  opacity: 0.6;
  cursor: default;
}

.guest-card {
  display: flex;
  align-items: center;
  gap: 8px;
}

.login-cta-btn {
  flex: 1;
  height: 36px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 7px;
  border-radius: 10px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 13px;
  font-weight: 500;
  transition: background 0.15s ease;
}

.login-cta-btn:hover {
  background: var(--accent-hover);
}

.dock-icon-btn {
  width: 30px;
  height: 30px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
  transition: background 0.15s ease, color 0.15s ease;
}

.dock-icon-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.bottom-nav {
  border-top: 1px solid var(--border-subtle);
  border-bottom: none;
  padding: 8px 10px 6px;
}
</style>
