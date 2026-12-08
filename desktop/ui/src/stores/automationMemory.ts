import { defineStore } from 'pinia'
import { ref } from 'vue'
import { rpc } from '@/bridge/rpc'
import type { AutomationRule, AutomationRun, KnowledgeDoc, MemoryCategory, MemoryItem } from '@/bridge/types'
import { useAppStore } from './app'
import { useWorkspaceStore } from './workspace'

export const useAutomationMemoryStore = defineStore('automationMemory', () => {
  const memories = ref<MemoryItem[]>([])
  const knowledgeDocs = ref<KnowledgeDoc[]>([])
  const automations = ref<AutomationRule[]>([])
  const runsByAutomation = ref<Record<string, AutomationRun[]>>({})
  const indexing = ref(false)

  let initialized = false

  function init(): void {
    if (initialized) return
    initialized = true

    rpc.on<{ automationId?: string; status?: string }>('automation.runCompleted', (payload) => {
      void loadAutomations()
      if (payload?.automationId) {
        void loadRuns(payload.automationId)
      }
      useAppStore().showToast(
        payload?.status === 'error' ? '自动化任务执行失败' : '自动化任务执行完成',
      )
    })
  }

  // --- Memories ---
  async function loadMemories(query = ''): Promise<void> {
    init()
    try {
      const method = query.trim() ? 'memory.search' : 'memory.list'
      const res = await rpc.call<{ memories?: MemoryItem[]; items?: MemoryItem[] } | MemoryItem[]>(method, {
        query: query.trim(),
      })
      memories.value = Array.isArray(res) ? res : (res?.memories ?? res?.items ?? [])
    } catch {
      // ignore
    }
  }

  async function saveMemory(category: MemoryCategory, content: string): Promise<void> {
    const wsId = useWorkspaceStore().activeWorkspace?.id
    await rpc.call('memory.save', { category, content, workspaceId: wsId })
    await loadMemories()
    useAppStore().showToast('记忆已保存')
  }

  async function deleteMemory(id: string): Promise<void> {
    await rpc.call('memory.delete', { id })
    await loadMemories()
    useAppStore().showToast('已删除记忆')
  }

  // --- Knowledge FTS5 ---
  async function loadKnowledge(query = ''): Promise<void> {
    init()
    try {
      const method = query.trim() ? 'knowledge.search' : 'knowledge.list'
      const res = await rpc.call<{ docs?: KnowledgeDoc[]; items?: KnowledgeDoc[] } | KnowledgeDoc[]>(method, {
        query: query.trim(),
      })
      knowledgeDocs.value = Array.isArray(res) ? res : (res?.docs ?? res?.items ?? [])
    } catch {
      // ignore
    }
  }

  async function indexWorkspaceFolder(folderPath?: string): Promise<void> {
    const target = folderPath || useWorkspaceStore().activeWorkspace?.path
    if (!target) {
      useAppStore().showToast('请先打开本地工作区目录')
      return
    }
    indexing.value = true
    try {
      const res = await rpc.call<{ indexedCount?: number }>('knowledge.indexFolder', { path: target })
      await loadKnowledge()
      useAppStore().showToast(`已完成资料库索引（${res?.indexedCount ?? knowledgeDocs.value.length} 篇文档）`)
    } finally {
      indexing.value = false
    }
  }

  async function deleteKnowledgeDoc(id: string): Promise<void> {
    await rpc.call('knowledge.delete', { docId: id })
    await loadKnowledge()
  }

  // --- Automations ---
  async function loadAutomations(): Promise<void> {
    init()
    try {
      const res = await rpc.call<{ automations?: AutomationRule[]; items?: AutomationRule[] } | AutomationRule[]>('automation.list')
      automations.value = Array.isArray(res) ? res : (res?.automations ?? res?.items ?? [])
    } catch {
      // ignore
    }
  }

  async function saveAutomation(rule: Partial<AutomationRule>): Promise<void> {
    const wsId = useWorkspaceStore().activeWorkspace?.id
    await rpc.call('automation.save', { ...rule, workspaceId: rule.workspaceId ?? wsId })
    await loadAutomations()
    useAppStore().showToast(`自动化「${rule.name || ''}」已保存`)
  }

  async function toggleAutomation(id: string, enabled: boolean): Promise<void> {
    await rpc.call('automation.toggle', { id, enabled })
    await loadAutomations()
  }

  async function deleteAutomation(id: string): Promise<void> {
    await rpc.call('automation.delete', { id })
    await loadAutomations()
    useAppStore().showToast('已删除自动化任务')
  }

  async function runAutomationNow(id: string): Promise<void> {
    await rpc.call('automation.runNow', { id })
    useAppStore().showToast('已触发立即执行')
  }

  async function loadRuns(automationId: string): Promise<void> {
    try {
      const res = await rpc.call<{ runs?: AutomationRun[]; items?: AutomationRun[] } | AutomationRun[]>('automation.listRuns', {
        id: automationId,
      })
      runsByAutomation.value = {
        ...runsByAutomation.value,
        [automationId]: Array.isArray(res) ? res : (res?.runs ?? res?.items ?? []),
      }
    } catch {
      // ignore
    }
  }

  return {
    memories,
    knowledgeDocs,
    automations,
    runsByAutomation,
    indexing,
    init,
    loadMemories,
    saveMemory,
    deleteMemory,
    loadKnowledge,
    indexWorkspaceFolder,
    deleteKnowledgeDoc,
    loadAutomations,
    saveAutomation,
    toggleAutomation,
    deleteAutomation,
    runAutomationNow,
    loadRuns,
  }
})
