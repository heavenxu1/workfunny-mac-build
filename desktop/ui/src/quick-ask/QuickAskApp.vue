<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { ArrowUp, Clipboard, ExternalLink, Paperclip, Shield, X } from 'lucide-vue-next'
import { rpc } from '@/bridge/rpc'
import type { AppSettings, ClipboardReadResult, ModelInfo, ThemeId } from '@/bridge/types'

const promptText = ref('')
const replyText = ref('')
const statusText = ref('只读快问已就绪 (read_only)')
const errorText = ref<string | null>(null)
const isSending = ref(false)
const quickMode = ref<'read_only' | 'plan'>('read_only')
const clipboardAttachEnabled = ref(false)
const clipboardPreview = ref<string | null>(null)
const attachedFiles = ref<Array<{ fileName: string; path: string; grantToken: string }>>([])
const activeSessionId = ref<string | null>(null)
const activeTurnId = ref<string | null>(null)
const defaultModelId = ref('glm-5.3-high')
const approvalPendingNotice = ref(false)

const unsubs: Array<() => void> = []

const canSend = computed(() => !isSending.value && promptText.value.trim().length > 0)

function applyTheme(themeId?: ThemeId | null): void {
  if (typeof document !== 'undefined' && themeId) {
    document.documentElement.setAttribute('data-theme', themeId)
  }
}

async function ensureSessionId(): Promise<string> {
  if (activeSessionId.value) return activeSessionId.value
  const created = await rpc.call<{ id?: string }>('chat.createSession', {
    title: '快问会话',
    modelId: defaultModelId.value,
  })
  const id = created?.id || `qa_${Date.now().toString(36)}`
  activeSessionId.value = id
  return id
}

async function readClipboardIfEnabled(): Promise<void> {
  if (!clipboardAttachEnabled.value) {
    clipboardPreview.value = null
    return
  }
  try {
    const res = await rpc.call<ClipboardReadResult>('quickAsk.readClipboard', { enabled: true })
    if (res?.allowed && res.text) {
      clipboardPreview.value = res.text
      statusText.value = '已按需读取剪贴板文本'
    } else {
      clipboardPreview.value = null
      if (res?.blockedReason) {
        statusText.value = '剪贴板内容受保护或为空，已跳过'
      }
    }
  } catch {
    clipboardPreview.value = null
  }
}

function toggleClipboardAttach(): void {
  clipboardAttachEnabled.value = !clipboardAttachEnabled.value
  if (clipboardAttachEnabled.value) {
    void readClipboardIfEnabled()
  } else {
    clipboardPreview.value = null
    statusText.value = '已关闭剪贴板自动附带'
  }
}

function handleDocumentDragOver(e: DragEvent): void {
  e.preventDefault()
  if (e.dataTransfer) {
    e.dataTransfer.dropEffect = 'copy'
  }
}

async function handleDocumentDrop(e: DragEvent): Promise<void> {
  e.preventDefault()
  const files = e.dataTransfer?.files ? Array.from(e.dataTransfer.files) : []
  if (files.length === 0) return

  errorText.value = null
  try {
    const sessionId = await ensureSessionId()
    const grantsRes = await rpc.issueDragDropGrants(files)
    const grants = grantsRes?.grants ?? []
    for (const grant of grants) {
      await rpc.call('chat.attachExternalFile', { sessionId, grantToken: grant.grantToken })
      attachedFiles.value.push({
        fileName: grant.fileName,
        path: grant.path,
        grantToken: grant.grantToken,
      })
    }
    if (grants.length > 0) {
      statusText.value = `已附加 ${grants.length} 个外部只读文件`
    }
  } catch (err) {
    errorText.value = err instanceof Error ? err.message : '附加拖入文件失败'
  }
}

async function handleSend(): Promise<void> {
  if (!canSend.value) return
  errorText.value = null
  approvalPendingNotice.value = false
  replyText.value = ''
  isSending.value = true
  statusText.value = `正在思考 (${quickMode.value})...`

  try {
    const sessionId = await ensureSessionId()
    const content = clipboardPreview.value
      ? `${promptText.value.trim()}\n\n[剪贴板上下文]\n${clipboardPreview.value}`
      : promptText.value.trim()

    const accepted = await rpc.call<{ turnId?: string }>('chat.send', {
      sessionId,
      modelId: defaultModelId.value,
      content,
      permissionMode: quickMode.value,
    })
    activeTurnId.value = accepted?.turnId ?? null
    promptText.value = ''
  } catch (err) {
    isSending.value = false
    errorText.value = err instanceof Error ? err.message : '发送失败'
    statusText.value = '发送失败'
  }
}

let lastQaCompositionEndAt: number | null = null

function onQaCompositionEnd(e: CompositionEvent): void {
  lastQaCompositionEndAt = e.timeStamp
}

function handleKeyDown(e: KeyboardEvent): void {
  if (e.key === 'Escape') {
    e.preventDefault()
    void rpc.call('quickAsk.hide').catch(() => {})
    return
  }
  if (e.key === 'Enter' && !e.shiftKey) {
    e.preventDefault()
    if (e.isComposing || e.keyCode === 229) return
    if (lastQaCompositionEndAt !== null && Math.abs(e.timeStamp - lastQaCompositionEndAt) < 50) {
      return
    }
    void handleSend()
  }
}

function hideWindow(): void {
  void rpc.call('quickAsk.hide').catch(() => {})
}

function openInMain(): void {
  void rpc.call('quickAsk.openInMain', { sessionId: activeSessionId.value }).catch(() => {})
}

onMounted(async () => {
  document.addEventListener('dragover', handleDocumentDragOver)
  document.addEventListener('drop', handleDocumentDrop)
  window.addEventListener('keydown', handleKeyDown)

  unsubs.push(
    rpc.on<{ theme?: ThemeId }>('app.themeChanged', (p) => applyTheme(p?.theme)),
    rpc.on('quickAsk.invoked', () => {
      void readClipboardIfEnabled()
    }),
    rpc.on<{ sessionId?: string; text?: string }>('chat.reasoning', (p) => {
      if (p?.sessionId && activeSessionId.value && p.sessionId !== activeSessionId.value) return
      if (!replyText.value && isSending.value) {
        statusText.value = `正在深度思考 (${quickMode.value})...`
      }
    }),
    rpc.on<{ sessionId?: string; text?: string }>('chat.delta', (p) => {
      if (p?.sessionId && activeSessionId.value && p.sessionId !== activeSessionId.value) return
      if (p?.text) {
        statusText.value = `正在输出 (${quickMode.value})...`
        replyText.value += p.text
      }
    }),
    rpc.on<{ sessionId?: string }>('chat.done', (p) => {
      if (p?.sessionId && activeSessionId.value && p.sessionId !== activeSessionId.value) return
      isSending.value = false
      statusText.value = '已完成'
    }),
    rpc.on<{ sessionId?: string; message?: string }>('chat.error', (p) => {
      if (p?.sessionId && activeSessionId.value && p.sessionId !== activeSessionId.value) return
      isSending.value = false
      errorText.value = p?.message || '请求异常'
      statusText.value = '异常'
    }),
    rpc.on<{ sessionId?: string }>('tool.confirmRequest', (p) => {
      if (p?.sessionId && activeSessionId.value && p.sessionId !== activeSessionId.value) return
      approvalPendingNotice.value = true
      statusText.value = '需要主窗口审批，已触发通知'
    }),
  )

  try {
    const settings = await rpc.call<AppSettings>('app.getSettings')
    applyTheme(settings?.theme)
    const models = await rpc.call<ModelInfo[]>('billing.models')
    if (Array.isArray(models) && models.length > 0 && models[0]?.id) {
      defaultModelId.value = models[0].id
    }
  } catch {
    // Use defaults if host is offline
  }
})

onUnmounted(() => {
  document.removeEventListener('dragover', handleDocumentDragOver)
  document.removeEventListener('drop', handleDocumentDrop)
  window.removeEventListener('keydown', handleKeyDown)
  for (const off of unsubs) off()
})
</script>

<template>
  <div class="qa-shell">
    <header class="qa-header">
      <div class="qa-brand">
        <Shield :size="14" />
        <span>WorkFunny 快问</span>
        <span class="qa-badge">{{ quickMode }}</span>
      </div>
      <div class="qa-actions">
        <button class="qa-icon-btn" title="在主窗口打开" @click="openInMain">
          <ExternalLink :size="14" />
          <span>主窗口</span>
        </button>
        <button class="qa-icon-btn" title="隐藏 (Esc)" @click="hideWindow">
          <X :size="14" />
        </button>
      </div>
    </header>

    <main class="qa-body">
      <div v-if="approvalPendingNotice" class="qa-banner">
        <span>此任务需要进一步权限审批，请前往主窗口处理。</span>
        <button class="qa-link-btn" @click="openInMain">立即前往</button>
      </div>

      <div v-if="attachedFiles.length > 0" class="qa-chips">
        <span v-for="f in attachedFiles" :key="f.grantToken" class="qa-chip">
          <Paperclip :size="12" />
          {{ f.fileName }}
        </span>
      </div>

      <div v-if="clipboardPreview" class="qa-clipboard-preview">
        已附带剪贴板 ({{ clipboardPreview.length }} 字符)
      </div>

      <div v-if="errorText" class="qa-error">{{ errorText }}</div>

      <div class="qa-reply">
        <pre v-if="replyText" class="qa-reply-pre">{{ replyText }}</pre>
        <div v-else class="qa-placeholder">
          输入问题开始只读快问，支持拖入外部文件（自动授予只读访问令牌）。按 Esc 隐藏窗口。
        </div>
      </div>
    </main>

    <footer class="qa-footer">
      <div class="qa-toolbar">
        <button
          class="qa-toggle-btn"
          :class="{ active: quickMode === 'plan' }"
          @click="quickMode = quickMode === 'read_only' ? 'plan' : 'read_only'"
        >
          模式: {{ quickMode === 'plan' ? 'Plan' : 'ReadOnly' }}
        </button>
        <button
          class="qa-toggle-btn"
          :class="{ active: clipboardAttachEnabled }"
          @click="toggleClipboardAttach"
        >
          <Clipboard :size="12" />
          <span>{{ clipboardAttachEnabled ? '已启用按需剪贴板' : '附带剪贴板' }}</span>
        </button>
        <span class="qa-status">{{ statusText }}</span>
      </div>

      <div class="qa-input-row">
        <label for="wf-qa-textarea" class="qa-sr-only">输入快问问题</label>
        <textarea
          id="wf-qa-textarea"
          v-model="promptText"
          class="qa-textarea"
          rows="2"
          placeholder="输入问题... (Enter 发送，Shift+Enter 换行)"
          @compositionend="onQaCompositionEnd"
        />
        <button class="qa-send-btn" :disabled="!canSend" @click="handleSend">
          <ArrowUp :size="16" />
        </button>
      </div>
    </footer>
  </div>
</template>

<style scoped>
.qa-shell {
  display: flex;
  flex-direction: column;
  height: 100vh;
  background: var(--bg-canvas, #fbfbf9);
  color: var(--text-primary, #1f2937);
  font-family: system-ui, -apple-system, 'Microsoft YaHei UI', sans-serif;
}
.qa-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 10px 14px;
  border-bottom: 1px solid var(--border-subtle, #e5e4de);
  background: var(--bg-surface, #ffffff);
  -webkit-app-region: drag;
  app-region: drag;
}
.qa-actions,
.qa-header button {
  -webkit-app-region: no-drag;
  app-region: no-drag;
}
.qa-sr-only {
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
.qa-brand {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 13px;
  font-weight: 600;
}
.qa-badge {
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 999px;
  background: rgba(16, 185, 129, 0.12);
  color: #059669;
}
.qa-actions {
  display: flex;
  align-items: center;
  gap: 6px;
}
.qa-icon-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  border: 1px solid var(--border-subtle, #e5e4de);
  background: transparent;
  color: inherit;
  border-radius: 6px;
  padding: 4px 8px;
  font-size: 12px;
  cursor: pointer;
}
.qa-body {
  flex: 1;
  overflow-y: auto;
  padding: 12px 14px;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.qa-banner {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 8px 10px;
  border-radius: 8px;
  background: #fef3c7;
  color: #92400e;
  font-size: 12px;
}
.qa-link-btn {
  border: none;
  background: #d97706;
  color: #fff;
  border-radius: 5px;
  padding: 3px 8px;
  cursor: pointer;
  font-size: 12px;
}
.qa-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.qa-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11px;
  padding: 3px 8px;
  border-radius: 6px;
  background: var(--bg-surface, #ffffff);
  border: 1px solid var(--border-subtle, #e5e4de);
}
.qa-clipboard-preview {
  font-size: 11px;
  color: #059669;
}
.qa-error {
  font-size: 12px;
  color: #dc2626;
}
.qa-reply {
  flex: 1;
  font-size: 13px;
  line-height: 1.55;
}
.qa-reply-pre {
  white-space: pre-wrap;
  word-break: break-word;
  margin: 0;
  font-family: inherit;
}
.qa-placeholder {
  color: var(--text-secondary, #6b7280);
  font-size: 12.5px;
}
.qa-footer {
  border-top: 1px solid var(--border-subtle, #e5e4de);
  padding: 10px 14px;
  background: var(--bg-surface, #ffffff);
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.qa-toolbar {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 11.5px;
}
.qa-toggle-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 8px;
  border-radius: 6px;
  border: 1px solid var(--border-subtle, #e5e4de);
  background: transparent;
  color: inherit;
  cursor: pointer;
  font-size: 11.5px;
}
.qa-toggle-btn.active {
  border-color: #10b981;
  color: #059669;
}
.qa-status {
  margin-left: auto;
  color: var(--text-secondary, #6b7280);
}
.qa-input-row {
  display: flex;
  gap: 8px;
  align-items: flex-end;
}
.qa-textarea {
  flex: 1;
  resize: none;
  border: 1px solid var(--border-subtle, #e5e4de);
  border-radius: 8px;
  padding: 8px 10px;
  font-size: 13px;
  background: var(--bg-canvas, #fbfbf9);
  color: inherit;
}
.qa-send-btn {
  width: 34px;
  height: 34px;
  border-radius: 8px;
  border: none;
  background: #10b981;
  color: #ffffff;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
}
.qa-send-btn:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
</style>
