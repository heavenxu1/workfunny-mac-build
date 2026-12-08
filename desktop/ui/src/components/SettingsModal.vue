<script setup lang="ts">
import { ref, watch } from 'vue'
import {
  CalendarCheck2,
  Check,
  Coins,
  Cpu,
  Download,
  FileArchive,
  FolderOpen,
  Info,
  LogIn,
  LogOut,
  Mic,
  Palette,
  ReceiptText,
  Shield,
  ShieldCheck,
  Sparkles,
  Ticket,
  User,
  X,
} from 'lucide-vue-next'
import { THEME_OPTIONS, useAppStore } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'
import { useChatStore } from '@/stores/chat'
import { rpc } from '@/bridge/rpc'
import type {
  ContextMenuStatusResult,
  DiagnosticLogsInfo,
  ExportDiagnosticsResult,
  PermissionMode,
  ThemeId,
} from '@/bridge/types'

type SettingsSection = 'account' | 'appearance' | 'capabilities' | 'about'

const appStore = useAppStore()
const authStore = useAuthStore()
const chatStore = useChatStore()

const activeSection = ref<SettingsSection>('account')
const logsInfo = ref<DiagnosticLogsInfo | null>(null)
const exportingLogs = ref(false)
const contextMenuStatus = ref<ContextMenuStatusResult | null>(null)
const togglingContextMenu = ref(false)
let backdropPointerDown = false

const permissionChoices: Array<{ id: PermissionMode; label: string; desc: string }> = [
  { id: 'default', label: '高危需确认（推荐）', desc: '工作区内读写正常放行，高危命令或越界操作前弹窗确认' },
  { id: 'read_only', label: '仅只读查阅', desc: '仅允许读取与搜索，禁止修改文件与运行终端' },
  { id: 'accept_edits', label: '改稿免确认', desc: '工作区内文件编辑自动放行，终端命令仍需确认' },
  { id: 'auto_execute', label: '全自动放行', desc: '工作区内读写与常规命令均免确认，适合高频开发' },
]

watch(
  () => appStore.settingsModalOpen,
  (open) => {
    if (open) {
      activeSection.value = authStore.isAuthenticated ? 'account' : 'appearance'
      void appStore.loadModelStatuses()
      void loadLogsInfo()
      void loadContextMenuStatus()
      if (authStore.isAuthenticated) {
        void authStore.refreshBilling()
      }
    }
  },
)

function onBackdropPointerDown(e: PointerEvent): void {
  backdropPointerDown = e.target === e.currentTarget
}

function onBackdropPointerUp(e: PointerEvent): void {
  if (backdropPointerDown && e.target === e.currentTarget) {
    appStore.settingsModalOpen = false
  }
  backdropPointerDown = false
}

async function loadContextMenuStatus(): Promise<void> {
  if (!rpc.isWebView) return
  try {
    contextMenuStatus.value = await rpc.call<ContextMenuStatusResult>('host.contextMenuStatus')
  } catch {
    contextMenuStatus.value = null
  }
}

async function toggleContextMenu(): Promise<void> {
  if (togglingContextMenu.value || !contextMenuStatus.value) return
  togglingContextMenu.value = true
  const nextEnabled = !contextMenuStatus.value.registered
  try {
    contextMenuStatus.value = await rpc.call<ContextMenuStatusResult>('host.setContextMenu', {
      enabled: nextEnabled,
    })
    appStore.showToast(nextEnabled ? '已开启右键快捷打开' : '已关闭右键快捷打开')
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '更新右键快捷菜单失败')
  } finally {
    togglingContextMenu.value = false
  }
}

async function loadLogsInfo(): Promise<void> {
  try {
    const res = await rpc.call<DiagnosticLogsInfo>('app.getLogsInfo')
    if (res && typeof res.logsDirectory === 'string') {
      logsInfo.value = res
    }
  } catch {
    logsInfo.value = null
  }
}

function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`
}

async function openLogsDir(): Promise<void> {
  try {
    await rpc.call('app.openLogsDir')
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '打开日志文件夹失败')
  }
}

async function exportDiagnostics(): Promise<void> {
  if (exportingLogs.value) return
  exportingLogs.value = true
  try {
    const res = await rpc.call<ExportDiagnosticsResult>('app.exportDiagnostics')
    await loadLogsInfo()
    appStore.showToast(`诊断包已导出（${res.includedFileCount} 份日志，${formatBytes(res.archiveBytes)}）`)
    if (res.archivePath) {
      await rpc.call('app.revealDiagnosticExport', { archivePath: res.archivePath }).catch(() => {})
    }
  } catch (err) {
    appStore.showToast(err instanceof Error ? err.message : '导出诊断包失败')
  } finally {
    exportingLogs.value = false
  }
}

async function selectTheme(id: ThemeId): Promise<void> {
  if (appStore.theme === id) return
  await appStore.saveSettings({ theme: id })
  appStore.showToast('外观主题已切换')
}

async function selectDefaultPermission(mode: PermissionMode): Promise<void> {
  chatStore.permissionMode = mode
  await appStore.saveSettings({ permissionMode: mode })
  appStore.showToast('默认执行权限已保存')
}

function openBillingFromSettings(tab: 'redeem' | 'history' = 'history'): void {
  appStore.settingsModalOpen = false
  appStore.openBillingModal(tab)
}

function openLoginFromSettings(): void {
  appStore.settingsModalOpen = false
  appStore.authModalOpen = true
}

async function handleConfirmLogout(): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: '退出当前账号？',
    message: `退出登录后将暂停使用云端模型，本地工作区文件与历史对话记录仍会安全保留。`,
    confirmText: '退出登录',
    cancelText: '继续使用',
    danger: true,
  })
  if (!ok) return
  await authStore.logout()
  appStore.settingsModalOpen = false
}
</script>

<template>
  <Transition name="modal-pop">
    <div
      v-if="appStore.settingsModalOpen"
      class="modal-backdrop"
      @pointerdown="onBackdropPointerDown"
      @pointerup="onBackdropPointerUp"
    >
      <div class="modal-card settings-shell liquid-glass">
        <!-- Left Navigation Rail -->
        <aside class="settings-nav">
          <div class="nav-brand">
            <Sparkles :size="14" class="brand-accent" />
            <span>个人中心</span>
          </div>

          <button
            type="button"
            class="snav-item"
            :class="{ active: activeSection === 'account' }"
            @click="activeSection = 'account'"
          >
            <User :size="15" />
            <span>我的账号</span>
          </button>

          <button
            type="button"
            class="snav-item"
            :class="{ active: activeSection === 'appearance' }"
            @click="activeSection = 'appearance'"
          >
            <Palette :size="15" />
            <span>外观与偏好</span>
          </button>

          <button
            type="button"
            class="snav-item"
            :class="{ active: activeSection === 'capabilities' }"
            @click="activeSection = 'capabilities'"
          >
            <Mic :size="15" />
            <span>离线语音与识图</span>
          </button>

          <button
            type="button"
            class="snav-item"
            :class="{ active: activeSection === 'about' }"
            @click="activeSection = 'about'"
          >
            <Info :size="15" />
            <span>关于与诊断</span>
          </button>
        </aside>

        <!-- Right Content Pane -->
        <div class="settings-main">
          <div class="pane-header">
            <h2 class="pane-title">
              {{
                activeSection === 'account'
                  ? '我的账号与积分权益'
                  : activeSection === 'appearance'
                    ? '外观主题与交互偏好'
                    : activeSection === 'capabilities'
                      ? '本地离线语音与文字识别'
                      : '关于 WorkFunny 与问题诊断'
              }}
            </h2>
            <button
              type="button"
              class="close-btn"
              aria-label="关闭设置"
              @click="appStore.settingsModalOpen = false"
            >
              <X :size="16" />
            </button>
          </div>

          <div class="pane-body">
            <!-- Section 1: Account & Credits -->
            <template v-if="activeSection === 'account'">
              <div v-if="authStore.isAuthenticated" class="profile-hero">
                <div class="hero-top">
                  <div class="hero-avatar">
                    {{ (authStore.user?.displayName || authStore.user?.email || 'U').slice(0, 1).toUpperCase() }}
                  </div>
                  <div class="hero-identity">
                    <div class="hero-name-row">
                      <span class="hero-name">{{ authStore.user?.displayName || 'WorkFunny 用户' }}</span>
                      <span class="plan-pill">{{ authStore.billing.planName || '个人版' }}</span>
                    </div>
                    <div class="hero-email selectable-text">
                      {{ authStore.user?.phone || (authStore.user?.email?.endsWith('@phone.workfunny.local') ? authStore.user?.displayName : authStore.user?.email) }}
                    </div>
                  </div>
                </div>

                <div class="credits-panel">
                  <div class="credits-stat">
                    <div class="stat-label">当前可用积分</div>
                    <div class="stat-value">
                      <Coins :size="16" class="accent-icon" />
                      <span>{{ authStore.billing.creditsBalance.toLocaleString() }}</span>
                    </div>
                  </div>
                  <div class="credits-btns">
                    <button
                      type="button"
                      class="action-btn primary"
                      @click="openBillingFromSettings('redeem')"
                    >
                      <Ticket :size="14" />
                      <span>卡密兑换</span>
                    </button>
                    <button
                      type="button"
                      class="action-btn soft"
                      :disabled="authStore.billing.checkedInToday || authStore.checkinLoading"
                      @click="authStore.checkin()"
                    >
                      <CalendarCheck2 :size="14" />
                      <span>
                        {{
                          authStore.billing.checkedInToday
                            ? '今日已签到'
                            : `每日签到 +${authStore.billing.nextCheckinCredits || 100}`
                        }}
                      </span>
                    </button>
                    <button type="button" class="action-btn outline" @click="openBillingFromSettings('history')">
                      <ReceiptText :size="14" />
                      <span>账单明细</span>
                    </button>
                  </div>
                </div>
              </div>

              <div v-else class="guest-hero">
                <div class="guest-title">登录 WorkFunny 账号</div>
                <p class="guest-desc">
                  登录后即可使用官方云端前沿大模型、同步账户积分权益并领取每日免费签到积分。
                </p>
                <button type="button" class="action-btn primary" @click="openLoginFromSettings">
                  <LogIn :size="14" />
                  <span>立即登录 / 注册账号</span>
                </button>
              </div>

              <div class="info-card">
                <div class="info-icon"><ShieldCheck :size="16" /></div>
                <div class="info-copy">
                  <div class="info-title">云端智能网关已自动托管</div>
                  <div class="info-desc">
                    已为您自动接入 WorkFunny 官方高速模型网关与上下文缓存加速，无需手动配置任何 API 地址或密钥。
                  </div>
                </div>
                <span class="status-pill ok">运行正常</span>
              </div>

              <div v-if="authStore.isAuthenticated" class="danger-zone">
                <div>
                  <div class="dz-title">退出当前账号</div>
                  <div class="dz-sub">本地工作区与历史会话将完整保留在本机</div>
                </div>
                <button type="button" class="logout-btn" @click="handleConfirmLogout">
                  <LogOut :size="14" />
                  <span>退出登录</span>
                </button>
              </div>
            </template>

            <!-- Section 2: Appearance & Preferences -->
            <template v-else-if="activeSection === 'appearance'">
              <section class="group-block">
                <div class="section-label">界面主题</div>
                <div class="theme-list">
                  <button
                    v-for="t in THEME_OPTIONS"
                    :key="t.id"
                    type="button"
                    class="theme-card"
                    :class="{ active: appStore.theme === t.id }"
                    @click="selectTheme(t.id)"
                  >
                    <span class="swatch" :style="{ background: t.swatch }" />
                    <span class="theme-info">
                      <span class="theme-name">{{ t.name }}</span>
                      <span class="theme-sub">{{ t.subtitle }}</span>
                    </span>
                    <Check v-if="appStore.theme === t.id" :size="16" class="theme-check" />
                  </button>
                </div>
              </section>

              <section class="group-block">
                <div class="section-label">
                  <Shield :size="13" />
                  <span>默认安全与执行模式</span>
                </div>
                <div class="perm-grid">
                  <button
                    v-for="p in permissionChoices"
                    :key="p.id"
                    type="button"
                    class="perm-card"
                    :class="{ active: appStore.permissionMode === p.id }"
                    @click="selectDefaultPermission(p.id)"
                  >
                    <div class="perm-card-head">
                      <span class="perm-card-title">{{ p.label }}</span>
                      <Check v-if="appStore.permissionMode === p.id" :size="14" class="theme-check" />
                    </div>
                    <div class="perm-card-desc">{{ p.desc }}</div>
                  </button>
                </div>
              </section>

              <section v-if="rpc.isWebView && contextMenuStatus" class="group-block">
                <div class="section-label">系统快捷集成</div>
                <div class="row-card">
                  <div class="row-copy">
                    <div class="row-title">Windows 资源管理器右键菜单</div>
                    <div class="row-sub">
                      在任意项目文件夹或文档上点击右键，即可快速通过 WorkFunny 打开分析
                    </div>
                  </div>
                  <button
                    type="button"
                    class="action-btn"
                    :class="contextMenuStatus.registered ? 'outline' : 'primary'"
                    :disabled="togglingContextMenu"
                    @click="toggleContextMenu"
                  >
                    <span>
                      {{
                        togglingContextMenu
                          ? '处理中…'
                          : contextMenuStatus.registered
                            ? '已开启 · 点击关闭'
                            : '一键开启'
                      }}
                    </span>
                  </button>
                </div>
              </section>
            </template>

            <!-- Section 3: Local Offline Voice & OCR -->
            <template v-else-if="activeSection === 'capabilities'">
              <p class="section-intro">
                以下语音听写与图片文字识别能力完全在您的电脑本地离线运行，保护隐私且不消耗云端积分，首次使用时按需下载即可。
              </p>

              <div class="model-list">
                <div
                  v-for="m in appStore.modelStatuses"
                  :key="m.modelId"
                  class="model-row"
                  :title="m.localDirectory"
                >
                  <div class="model-icon-box">
                    <Cpu :size="16" />
                  </div>
                  <div class="model-info">
                    <div class="model-name">{{ m.displayName }}</div>
                    <div class="model-sub">离线加速组件 · 约 {{ m.estimatedSizeMb }} MB</div>
                    <div
                      v-if="
                        appStore.modelDownloadProgress?.modelId === m.modelId &&
                        appStore.modelDownloadProgress?.stage === 'downloading'
                      "
                      class="inline-progress"
                    >
                      <div
                        class="inline-progress-fill"
                        :style="{ width: `${appStore.modelDownloadProgress.percent}%` }"
                      />
                    </div>
                  </div>
                  <span v-if="m.installed" class="status-pill ok">已就绪</span>
                  <button
                    v-else
                    type="button"
                    class="action-btn soft"
                    :disabled="
                      appStore.modelDownloadProgress?.modelId === m.modelId &&
                      appStore.modelDownloadProgress?.stage === 'downloading'
                    "
                    @click="appStore.downloadModel(m.modelId)"
                  >
                    <Download :size="13" />
                    <span>
                      {{
                        appStore.modelDownloadProgress?.modelId === m.modelId &&
                        appStore.modelDownloadProgress?.stage === 'downloading'
                          ? `${appStore.modelDownloadProgress.percent.toFixed(0)}%`
                          : '下载启用'
                      }}
                    </span>
                  </button>
                </div>
                <div v-if="appStore.modelStatuses.length === 0" class="empty-hint">
                  正在读取本地离线组件状态…
                </div>
              </div>
            </template>

            <!-- Section 4: About & Diagnostics -->
            <template v-else>
              <div class="about-card">
                <div class="about-logo">
                  <Sparkles :size="20" />
                </div>
                <div class="about-meta">
                  <div class="about-name">WorkFunny Desktop</div>
                  <div class="about-ver">版本 v3.2.0 · 智能办公与研发桌面工作台</div>
                </div>
                <span class="status-pill ok">官方正式版</span>
              </div>

              <section class="group-block">
                <div class="section-label">故障排查与诊断支持</div>
                <div class="row-card">
                  <div class="row-copy">
                    <div class="row-title">运行日志与脱敏诊断包</div>
                    <div class="row-sub">
                      {{
                        logsInfo
                          ? `本地共 ${logsInfo.fileCount} 份日志（${formatBytes(logsInfo.totalBytes)}），自动脱敏并滚动保留 14 天`
                          : '遇到异常时可一键导出脱敏诊断包发送给技术支持定位问题'
                      }}
                    </div>
                  </div>
                  <div class="row-actions">
                    <button type="button" class="action-btn outline" @click="openLogsDir">
                      <FolderOpen :size="13" />
                      <span>日志目录</span>
                    </button>
                    <button
                      type="button"
                      class="action-btn primary"
                      :disabled="exportingLogs"
                      @click="exportDiagnostics"
                    >
                      <FileArchive :size="13" />
                      <span>{{ exportingLogs ? '正在导出…' : '导出诊断包' }}</span>
                    </button>
                  </div>
                </div>
              </section>
            </template>
          </div>
        </div>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.modal-backdrop {
  position: fixed;
  inset: 0;
  background: rgba(8, 12, 18, 0.32);
  backdrop-filter: blur(2px);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 50;
}

.settings-shell {
  width: 660px;
  max-width: calc(100vw - 32px);
  height: min(520px, calc(100vh - 48px));
  border-radius: 18px;
  display: flex;
  overflow: hidden;
}

.settings-nav {
  width: 178px;
  flex-shrink: 0;
  padding: 16px 10px;
  background: var(--bg-sidebar);
  border-right: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.nav-brand {
  display: flex;
  align-items: center;
  gap: 7px;
  padding: 4px 10px 12px;
  font-size: 13.5px;
  font-weight: 600;
  color: var(--text-primary);
}

.brand-accent,
.accent-icon {
  color: var(--accent);
}

.snav-item {
  width: 100%;
  padding: 8px 11px;
  border-radius: 9px;
  display: flex;
  align-items: center;
  gap: 9px;
  font-size: 13px;
  color: var(--text-secondary);
  text-align: left;
  transition: background 0.14s ease, color 0.14s ease;
}

.snav-item:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.snav-item.active {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.settings-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
}

.pane-header {
  height: 52px;
  flex-shrink: 0;
  padding: 0 18px 0 22px;
  border-bottom: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.pane-title {
  margin: 0;
  font-size: 15px;
  font-weight: 600;
}

.close-btn {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.close-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.pane-body {
  flex: 1;
  overflow-y: auto;
  padding: 18px 22px 22px;
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.profile-hero,
.guest-hero {
  padding: 16px;
  border-radius: 14px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.hero-top {
  display: flex;
  align-items: center;
  gap: 12px;
}

.hero-avatar {
  width: 44px;
  height: 44px;
  border-radius: 12px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 18px;
  font-weight: 700;
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.hero-identity {
  flex: 1;
  min-width: 0;
}

.hero-name-row {
  display: flex;
  align-items: center;
  gap: 8px;
}

.hero-name {
  font-size: 15px;
  font-weight: 600;
}

.plan-pill {
  padding: 2px 8px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.hero-email {
  margin-top: 2px;
  font-size: 12.5px;
  color: var(--text-muted);
}

.credits-panel {
  padding-top: 12px;
  border-top: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
}

.stat-label {
  font-size: 11.5px;
  color: var(--text-muted);
}

.stat-value {
  margin-top: 2px;
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 20px;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
}

.credits-btns,
.row-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}

.guest-title {
  font-size: 15px;
  font-weight: 600;
}

.guest-desc,
.section-intro {
  margin: 0;
  font-size: 12.5px;
  line-height: 1.6;
  color: var(--text-secondary);
}

.info-card,
.about-card,
.row-card {
  padding: 13px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.info-icon,
.about-logo,
.model-icon-box {
  width: 34px;
  height: 34px;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.info-copy,
.about-meta,
.row-copy {
  flex: 1;
  min-width: 0;
}

.info-title,
.about-name,
.row-title {
  font-size: 13px;
  font-weight: 600;
}

.info-desc,
.about-ver,
.row-sub {
  margin-top: 3px;
  font-size: 12px;
  line-height: 1.5;
  color: var(--text-muted);
}

.status-pill {
  flex-shrink: 0;
  padding: 3px 9px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
}

.status-pill.ok {
  background: var(--accent-soft);
  color: var(--accent);
}

.danger-zone {
  margin-top: auto;
  padding: 12px 14px;
  border-radius: 12px;
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.dz-title {
  font-size: 13px;
  font-weight: 600;
}

.dz-sub {
  margin-top: 2px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.logout-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 32px;
  padding: 0 12px;
  border-radius: 8px;
  background: var(--danger-soft);
  color: var(--danger);
  font-size: 12.5px;
  font-weight: 500;
}

.logout-btn:hover {
  background: var(--danger);
  color: #ffffff;
}

.group-block {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.section-label {
  display: flex;
  align-items: center;
  gap: 5px;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-secondary);
}

.theme-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.theme-card {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 12px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  text-align: left;
  transition: border-color 0.15s ease, background 0.15s ease;
}

.theme-card:hover {
  background: var(--bg-surface-hover);
}

.theme-card.active {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-ring);
}

.swatch {
  width: 34px;
  height: 34px;
  border-radius: 9px;
  border: 1px solid var(--border-strong);
  flex-shrink: 0;
}

.theme-info {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.theme-name {
  font-size: 13px;
  font-weight: 600;
}

.theme-sub {
  font-size: 11.5px;
  color: var(--text-muted);
}

.theme-check {
  color: var(--accent);
  flex-shrink: 0;
}

.perm-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px;
}

.perm-card {
  padding: 10px 12px;
  border-radius: 11px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  text-align: left;
  display: flex;
  flex-direction: column;
  gap: 4px;
  transition: border-color 0.15s ease, background 0.15s ease;
}

.perm-card:hover {
  background: var(--bg-surface-hover);
}

.perm-card.active {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-ring);
}

.perm-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}

.perm-card-title {
  font-size: 12.5px;
  font-weight: 600;
}

.perm-card-desc {
  font-size: 11.5px;
  line-height: 1.45;
  color: var(--text-muted);
}

.action-btn {
  height: 32px;
  padding: 0 12px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  font-size: 12.5px;
  font-weight: 500;
  white-space: nowrap;
  transition: background 0.14s ease, color 0.14s ease, border-color 0.14s ease, opacity 0.14s ease;
}

.action-btn:disabled {
  opacity: 0.6;
  cursor: default;
}

.action-btn.primary {
  background: var(--accent);
  color: var(--text-on-accent);
}

.action-btn.primary:hover:not(:disabled) {
  background: var(--accent-hover);
}

.action-btn.soft {
  background: var(--accent-soft);
  color: var(--accent);
}

.action-btn.soft:hover:not(:disabled) {
  background: var(--accent);
  color: var(--text-on-accent);
}

.action-btn.outline {
  background: var(--bg-canvas);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
}

.action-btn.outline:hover:not(:disabled) {
  background: var(--bg-surface-hover);
  border-color: var(--border-strong);
  color: var(--text-primary);
}

.model-list {
  display: flex;
  flex-direction: column;
  gap: 9px;
}

.model-row {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 12px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.model-info {
  flex: 1;
  min-width: 0;
}

.model-name {
  font-size: 13px;
  font-weight: 600;
}

.model-sub {
  margin-top: 2px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.inline-progress {
  margin-top: 6px;
  height: 4px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  overflow: hidden;
}

.inline-progress-fill {
  height: 100%;
  background: var(--accent);
  transition: width 0.15s ease;
}

.empty-hint {
  padding: 24px 12px;
  text-align: center;
  font-size: 12.5px;
  color: var(--text-muted);
}
</style>
