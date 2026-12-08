<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { Brain, Clock, Database, FolderSearch, History, Play, Plus, Search, Trash2, X } from 'lucide-vue-next'
import { useAutomationMemoryStore } from '@/stores/automationMemory'
import { useAppStore } from '@/stores/app'
import { useChatStore } from '@/stores/chat'
import type { AutomationRule, AutomationRun, MemoryCategory } from '@/bridge/types'

const store = useAutomationMemoryStore()
const appStore = useAppStore()
const chatStore = useChatStore()

const activeTab = ref<'memory' | 'knowledge' | 'automation'>('memory')
const memoryQuery = ref('')
const knowledgeQuery = ref('')

const newMemoryCategory = ref<MemoryCategory>('preference')
const newMemoryContent = ref('')

const autoModalOpen = ref(false)
const autoForm = ref<Partial<AutomationRule>>({
  id: '',
  name: '',
  prompt: '',
  schedule: '0 9 * * *',
  enabled: true,
})

const runsModalAutoId = ref<string | null>(null)

onMounted(() => {
  void store.loadMemories()
  void store.loadKnowledge()
  void store.loadAutomations()
})

async function submitMemory(): Promise<void> {
  if (!newMemoryContent.value.trim()) return
  await store.saveMemory(newMemoryCategory.value, newMemoryContent.value.trim())
  newMemoryContent.value = ''
}

function openNewAutomation(): void {
  autoForm.value = { id: '', name: '', prompt: '', schedule: '0 9 * * *', enabled: true }
  autoModalOpen.value = true
}

function openEditAutomation(rule: AutomationRule): void {
  autoForm.value = { ...rule }
  autoModalOpen.value = true
}

async function submitAutomation(): Promise<void> {
  if (!autoForm.value.name?.trim() || !autoForm.value.prompt?.trim()) return
  await store.saveAutomation(autoForm.value)
  autoModalOpen.value = false
}

async function openRuns(id: string): Promise<void> {
  runsModalAutoId.value = id
  await store.loadRuns(id)
}

async function openRunSession(run: AutomationRun): Promise<void> {
  if (!run.sessionId) return
  runsModalAutoId.value = null
  appStore.activeView = 'chat'
  await chatStore.loadSessions()
  await chatStore.selectSession(run.sessionId, true)
}

function categoryLabel(cat: MemoryCategory): string {
  return cat === 'preference' ? '用户偏好' : cat === 'project' ? '项目事实' : '通用事实'
}

async function confirmDeleteMemory(id: string, content: string): Promise<void> {
  const preview = content.length > 36 ? `${content.slice(0, 36)}…` : content
  const ok = await appStore.requestConfirm({
    title: '删除这条跨会话记忆？',
    message: `确认移除记忆「${preview}」吗？删除后后续新对话将不再自动引用该偏好。`,
    confirmText: '确认删除',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await store.deleteMemory(id)
  }
}

async function confirmDeleteKnowledgeDoc(id: string, title: string): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `移除索引文档「${title}」？`,
    message: '仅从本地全文索引库移除该条目，不会删除磁盘上的原始文件。',
    confirmText: '确认移除',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await store.deleteKnowledgeDoc(id)
  }
}

async function confirmDeleteAutomation(rule: AutomationRule): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `删除定时任务「${rule.name}」？`,
    message: '删除后该定时调度将立即停止且不可恢复，如仅需暂停可点击「已启用」切换为停用。',
    confirmText: '确认删除',
    cancelText: '保留任务',
    danger: true,
  })
  if (ok) {
    await store.deleteAutomation(rule.id)
  }
}
</script>

<template>
  <main class="view-page">
    <div class="view-header">
      <div>
        <h1 class="view-title">自动化与记忆</h1>
        <p class="view-sub">跨会话长期记忆、SQLite FTS5 本地资料库索引与定时任务调度</p>
      </div>
      <div class="seg-tabs">
        <button type="button" class="seg-btn" :class="{ active: activeTab === 'memory' }" @click="activeTab = 'memory'">
          <Brain :size="13" />
          <span>跨会话记忆 ({{ store.memories.length }})</span>
        </button>
        <button type="button" class="seg-btn" :class="{ active: activeTab === 'knowledge' }" @click="activeTab = 'knowledge'">
          <Database :size="13" />
          <span>本地资料库 ({{ store.knowledgeDocs.length }})</span>
        </button>
        <button type="button" class="seg-btn" :class="{ active: activeTab === 'automation' }" @click="activeTab = 'automation'">
          <Clock :size="13" />
          <span>定时自动化 ({{ store.automations.length }})</span>
        </button>
      </div>
    </div>

    <!-- Tab 1: Cross-session Memory -->
    <section v-if="activeTab === 'memory'" class="tab-section">
      <div class="toolbar">
        <div class="search-box">
          <Search :size="14" class="search-icon" />
          <input
            v-model="memoryQuery"
            type="text"
            placeholder="搜索长期记忆…"
            @input="store.loadMemories(memoryQuery)"
          />
        </div>
      </div>

      <div class="add-memory-card">
        <select v-model="newMemoryCategory">
          <option value="preference">用户偏好</option>
          <option value="project">项目事实</option>
          <option value="fact">通用事实</option>
        </select>
        <input
          v-model="newMemoryContent"
          type="text"
          placeholder="新增跨会话记忆，例如：代码生成默认使用中文注释…"
          @keydown.enter="submitMemory"
        />
        <button type="button" class="primary-btn" @click="submitMemory">
          <Plus :size="14" />
          <span>添加记忆</span>
        </button>
      </div>

      <div class="list-stack">
        <div v-for="m in store.memories" :key="m.id" class="row-card">
          <div class="row-main">
            <span class="badge">{{ categoryLabel(m.category) }}</span>
            <span class="row-text selectable-text">{{ m.content }}</span>
          </div>
          <button type="button" class="ghost-btn danger" title="删除记忆" @click="confirmDeleteMemory(m.id, m.content)">
            <Trash2 :size="13" />
          </button>
        </div>
        <div v-if="store.memories.length === 0" class="empty-box">暂无长期记忆。</div>
      </div>
    </section>

    <!-- Tab 2: Local Knowledge FTS5 -->
    <section v-else-if="activeTab === 'knowledge'" class="tab-section">
      <div class="toolbar">
        <div class="search-box">
          <Search :size="14" class="search-icon" />
          <input
            v-model="knowledgeQuery"
            type="text"
            placeholder="FTS5 全文检索本地资料库…"
            @input="store.loadKnowledge(knowledgeQuery)"
          />
        </div>
        <button type="button" class="primary-btn" :disabled="store.indexing" @click="store.indexWorkspaceFolder()">
          <FolderSearch :size="14" />
          <span>{{ store.indexing ? '索引中…' : '索引当前工作区' }}</span>
        </button>
      </div>

      <div class="list-stack">
        <div v-for="doc in store.knowledgeDocs" :key="doc.id" class="row-card">
          <div class="doc-main">
            <div class="doc-title">{{ doc.title }}</div>
            <div v-if="doc.path" class="doc-path">{{ doc.path }}</div>
            <div v-if="doc.snippet" class="doc-snippet selectable-text">{{ doc.snippet }}</div>
          </div>
          <button type="button" class="ghost-btn danger" title="从索引移除" @click="confirmDeleteKnowledgeDoc(doc.id, doc.title)">
            <Trash2 :size="13" />
          </button>
        </div>
        <div v-if="store.knowledgeDocs.length === 0" class="empty-box">
          暂无已索引文档，点击右上角「索引当前工作区」建立 FTS5 全文索引。
        </div>
      </div>
    </section>

    <!-- Tab 3: Scheduled Automations -->
    <section v-else class="tab-section">
      <div class="toolbar">
        <div class="hint-text">支持标准 5 段 Cron 表达式（如 <code>0 9 * * *</code> 每日 09:00）</div>
        <button type="button" class="primary-btn" @click="openNewAutomation">
          <Plus :size="14" />
          <span>新建自动化</span>
        </button>
      </div>

      <div class="list-stack">
        <div v-for="rule in store.automations" :key="rule.id" class="row-card">
          <div class="doc-main" @click="openEditAutomation(rule)" style="cursor: pointer">
            <div class="auto-head">
              <span class="doc-title">{{ rule.name }}</span>
              <span class="cron-tag">{{ rule.schedule }}</span>
            </div>
            <div class="doc-snippet">{{ rule.prompt }}</div>
          </div>
          <div class="row-actions">
            <button type="button" class="ghost-btn" title="立即执行" @click="store.runAutomationNow(rule.id)">
              <Play :size="13" />
              <span>立即执行</span>
            </button>
            <button type="button" class="ghost-btn" title="执行历史" @click="openRuns(rule.id)">
              <History :size="13" />
            </button>
            <button
              type="button"
              class="toggle-btn"
              :class="{ on: rule.enabled }"
              @click="store.toggleAutomation(rule.id, !rule.enabled)"
            >
              {{ rule.enabled ? '已启用' : '已停用' }}
            </button>
            <button type="button" class="ghost-btn danger" title="删除任务" @click="confirmDeleteAutomation(rule)">
              <Trash2 :size="13" />
            </button>
          </div>
        </div>
        <div v-if="store.automations.length === 0" class="empty-box">暂无定时自动化任务。</div>
      </div>
    </section>

    <!-- Automation Editor Modal -->
    <Transition name="spring-pop">
      <div v-if="autoModalOpen" class="modal-backdrop" @click.self="autoModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>{{ autoForm.id ? '编辑自动化任务' : '新建自动化任务' }}</h3>
            <button type="button" class="icon-close" @click="autoModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <label>任务名称</label>
            <input v-model="autoForm.name" type="text" placeholder="例如 每日代码巡检" />
            <label>Cron 调度表达式</label>
            <input v-model="autoForm.schedule" type="text" placeholder="0 9 * * *" />
            <label>执行 Prompt</label>
            <textarea v-model="autoForm.prompt" rows="5" placeholder="描述定时任务要执行的具体指令…" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="autoModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitAutomation">保存任务</button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Automation Runs History Modal -->
    <Transition name="spring-pop">
      <div v-if="runsModalAutoId" class="modal-backdrop" @click.self="runsModalAutoId = null">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>执行历史</h3>
            <button type="button" class="icon-close" @click="runsModalAutoId = null"><X :size="16" /></button>
          </div>
          <div class="runs-list">
            <div v-for="run in store.runsByAutomation[runsModalAutoId] ?? []" :key="run.id" class="run-item">
              <div class="run-meta">
                <span class="badge" :class="run.status">{{ run.status }}</span>
                <span class="run-time">{{ run.startedAt }}</span>
                <button
                  v-if="run.sessionId"
                  type="button"
                  class="ghost-btn"
                  style="margin-left: auto; padding: 2px 10px; font-size: 12px"
                  @click="openRunSession(run)"
                >
                  查看执行回放
                </button>
              </div>
              <pre v-if="run.output" class="run-out selectable-text">{{ run.output }}</pre>
            </div>
            <div v-if="(store.runsByAutomation[runsModalAutoId] ?? []).length === 0" class="empty-box">
              暂无执行记录
            </div>
          </div>
        </div>
      </div>
    </Transition>
  </main>
</template>

<style scoped>
.view-page {
  flex: 1;
  min-width: 0;
  height: 100%;
  overflow-y: auto;
  padding: 22px 26px;
  background: var(--bg-canvas);
  display: flex;
  flex-direction: column;
  gap: 18px;
}

.view-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
}

.view-title {
  margin: 0;
  font-size: 19px;
  font-weight: 600;
}

.view-sub {
  margin: 4px 0 0;
  font-size: 12.5px;
  color: var(--text-secondary);
}

.seg-tabs {
  display: flex;
  gap: 3px;
  padding: 3px;
  border-radius: 10px;
  background: var(--bg-surface-hover);
}

.seg-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 12px;
  border-radius: 7px;
  font-size: 12.5px;
  color: var(--text-secondary);
}

.seg-btn.active {
  background: var(--bg-surface);
  color: var(--text-primary);
  font-weight: 600;
}

.tab-section {
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.search-box {
  flex: 1;
  display: flex;
  align-items: center;
  gap: 8px;
  height: 36px;
  padding: 0 12px;
  border-radius: 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.search-icon {
  color: var(--text-muted);
}

.search-box input {
  flex: 1;
  border: none;
  outline: none;
  background: transparent;
  font-size: 13px;
}

.add-memory-card {
  display: flex;
  gap: 8px;
  padding: 10px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.add-memory-card select,
.add-memory-card input {
  height: 34px;
  padding: 0 10px;
  border-radius: 8px;
  border: 1px solid var(--border-strong);
  background: var(--bg-canvas);
  font-size: 12.5px;
  outline: none;
}

.add-memory-card input {
  flex: 1;
}

.list-stack {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.row-card {
  padding: 12px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.row-main {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 10px;
}

.row-text {
  font-size: 13px;
  line-height: 1.5;
}

.doc-main {
  flex: 1;
  min-width: 0;
}

.doc-title {
  font-size: 13.5px;
  font-weight: 600;
}

.doc-path {
  font-size: 11px;
  color: var(--text-muted);
  font-family: 'Cascadia Code', Consolas, monospace;
}

.doc-snippet {
  margin-top: 4px;
  font-size: 12px;
  color: var(--text-secondary);
}

.auto-head {
  display: flex;
  align-items: center;
  gap: 8px;
}

.cron-tag {
  padding: 1px 7px;
  border-radius: 6px;
  font-size: 11px;
  font-family: 'Cascadia Code', Consolas, monospace;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.badge {
  padding: 2px 8px;
  border-radius: 6px;
  font-size: 11px;
  font-weight: 600;
  background: var(--accent-soft);
  color: var(--accent);
  flex-shrink: 0;
}

.badge.error {
  background: var(--danger-soft);
  color: var(--danger);
}

.row-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.primary-btn,
.ghost-btn,
.toggle-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 6px 12px;
  border-radius: 9px;
  font-size: 12.5px;
  font-weight: 500;
}

.primary-btn {
  background: var(--accent);
  color: var(--text-on-accent);
}

.primary-btn:hover:not(:disabled) {
  background: var(--accent-hover);
}

.ghost-btn {
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.ghost-btn:hover {
  color: var(--text-primary);
}

.ghost-btn.danger:hover {
  background: var(--danger-soft);
  color: var(--danger);
}

.toggle-btn {
  background: var(--bg-surface-hover);
  color: var(--text-muted);
}

.toggle-btn.on {
  background: var(--accent-soft);
  color: var(--accent);
}

.hint-text {
  font-size: 12px;
  color: var(--text-muted);
}

.empty-box {
  padding: 32px;
  text-align: center;
  border-radius: 12px;
  border: 1px dashed var(--border-strong);
  color: var(--text-muted);
  font-size: 13px;
}

.modal-backdrop {
  position: fixed;
  inset: 0;
  background: rgba(0, 0, 0, 0.3);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 60;
}

.modal-card {
  width: 480px;
  max-width: calc(100vw - 32px);
  border-radius: 18px;
  padding: 18px 20px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.modal-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.modal-head h3 {
  margin: 0;
  font-size: 15.5px;
}

.icon-close {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.form-body {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.form-body label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.form-body input,
.form-body textarea {
  padding: 8px 10px;
  border-radius: 9px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  font-size: 13px;
  outline: none;
}

.modal-foot {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.runs-list {
  max-height: 360px;
  overflow-y: auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.run-item {
  padding: 10px;
  border-radius: 10px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.run-meta {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 6px;
}

.run-time {
  font-size: 11px;
  color: var(--text-muted);
}

.run-out {
  margin: 0;
  font-size: 12px;
  white-space: pre-wrap;
}
</style>
