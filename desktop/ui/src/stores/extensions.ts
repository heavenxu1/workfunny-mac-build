import { defineStore } from 'pinia'
import { ref } from 'vue'
import { rpc } from '@/bridge/rpc'
import type {
  CapabilityPackInfo,
  CustomAgentDto,
  CustomAgentSaveRequest,
  ExpertPreset,
  ExpertSeed,
  MarketplaceItem,
  McpServerConfig,
  PluginTrustHooksRequest,
  QuickCommandItemDto,
  SkillItem,
} from '@/bridge/types'
import { useAppStore } from './app'

export const useExtensionsStore = defineStore('extensions', () => {
  const skills = ref<SkillItem[]>([])
  const experts = ref<ExpertPreset[]>([])
  const customAgents = ref<CustomAgentDto[]>([])
  const expertSeeds = ref<ExpertSeed[]>([])
  const seedCategories = ref<string[]>([])
  const mcps = ref<McpServerConfig[]>([])
  const marketplaceItems = ref<MarketplaceItem[]>([])
  const quickCommands = ref<QuickCommandItemDto[]>([])
  const plugins = ref<CapabilityPackInfo[]>([])
  const loading = ref(false)

  async function loadSkills(): Promise<void> {
    try {
      const res = await rpc.call<{ skills?: SkillItem[] } | SkillItem[]>('ext.listSkills')
      skills.value = Array.isArray(res) ? res : (res?.skills ?? [])
    } catch {
      // ignore
    }
  }

  async function getSkillContent(name: string): Promise<string> {
    const res = await rpc.call<{ content?: string }>('ext.getSkillContent', { name })
    return res?.content ?? ''
  }

  async function saveSkill(skill: SkillItem): Promise<void> {
    await rpc.call('ext.saveSkill', skill)
    await loadSkills()
    useAppStore().showToast(`技能「${skill.name}」已保存`)
  }

  async function deleteSkill(name: string): Promise<void> {
    await rpc.call('ext.deleteSkill', { name })
    await loadSkills()
    useAppStore().showToast(`已删除技能「${name}」`)
  }

  async function loadExperts(): Promise<void> {
    try {
      const res = await rpc.call<{ experts?: ExpertPreset[] } | ExpertPreset[]>('ext.listExperts')
      experts.value = Array.isArray(res) ? res : (res?.experts ?? [])
    } catch {
      // ignore
    }
  }

  async function loadCustomAgents(workspaceRoot?: string): Promise<void> {
    try {
      const res = await rpc.call<CustomAgentDto[]>(
        'ext.listCustomAgents',
        workspaceRoot ? { workspaceRoot } : {},
      )
      customAgents.value = Array.isArray(res) ? res : []
    } catch {
      // ignore
    }
  }

  async function saveCustomAgent(payload: CustomAgentSaveRequest): Promise<CustomAgentDto | null> {
    const saved = await rpc.call<CustomAgentDto>('ext.saveCustomAgent', payload)
    await loadCustomAgents(payload.workspaceRoot)
    useAppStore().showToast(`子Agent「${saved?.name || payload.name}」已保存`)
    return saved ?? null
  }

  async function deleteCustomAgent(id: string, scope: 'global' | 'workspace', workspaceRoot?: string): Promise<boolean> {
    const res = await rpc.call<{ deleted?: boolean }>('ext.deleteCustomAgent', { id, scope, workspaceRoot })
    await loadCustomAgents(workspaceRoot)
    if (res?.deleted) {
      useAppStore().showToast(`已删除子Agent「${id}」`)
      return true
    }
    return false
  }

  async function saveExpert(expert: Partial<ExpertPreset>): Promise<void> {
    await rpc.call('ext.saveExpert', expert)
    await loadExperts()
    useAppStore().showToast(`专家「${expert.name || ''}」已保存`)
  }

  async function deleteExpert(id: string): Promise<void> {
    await rpc.call('ext.deleteExpert', { id })
    await loadExperts()
    useAppStore().showToast('已删除专家预设')
  }

  async function loadExpertSeeds(category?: string, query?: string): Promise<void> {
    try {
      const [seeds, cats] = await Promise.all([
        rpc.call<ExpertSeed[]>('ext.listExpertSeeds', { category, query }),
        seedCategories.value.length > 0
          ? Promise.resolve(seedCategories.value)
          : rpc.call<string[]>('ext.getExpertSeedCategories').catch(() => [] as string[]),
      ])
      if (Array.isArray(seeds)) {
        expertSeeds.value = seeds
      }
      if (Array.isArray(cats) && cats.length > 0) {
        seedCategories.value = cats
      }
    } catch {
      // ignore
    }
  }

  async function installExpertSeed(seedId: string, cloneForEdit = false): Promise<ExpertPreset | null> {
    const installed = await rpc.call<ExpertPreset>('ext.installExpertSeed', { seedId, cloneForEdit })
    await loadExperts()
    return installed
  }

  function resolveExpertName(expertId: string | null | undefined): string | null {
    if (!expertId) return null
    const agent = customAgents.value.find((a) => a.id === expertId)
    if (agent?.name) return agent.name
    const custom = experts.value.find((e) => e.id === expertId)
    if (custom?.name) return custom.name
    const seed = expertSeeds.value.find((s) => s.id === expertId)
    if (seed?.name) return seed.name
    return null
  }

  let expertCatalogPromise: Promise<void> | null = null

  function ensureExpertCatalogLoaded(): Promise<void> {
    if (experts.value.length > 0 && expertSeeds.value.length > 0 && customAgents.value.length > 0) {
      return Promise.resolve()
    }
    if (!expertCatalogPromise) {
      expertCatalogPromise = Promise.allSettled([
        experts.value.length === 0 ? loadExperts() : Promise.resolve(),
        loadCustomAgents(),
        expertSeeds.value.length === 0 ? loadExpertSeeds() : Promise.resolve(),
      ]).then(() => {
        expertCatalogPromise = null
      })
    }
    return expertCatalogPromise
  }

  async function loadMcps(): Promise<void> {
    try {
      const res = await rpc.call<{ servers?: McpServerConfig[] } | McpServerConfig[]>('ext.listMcps')
      mcps.value = Array.isArray(res) ? res : (res?.servers ?? [])
    } catch {
      // ignore
    }
  }

  async function saveMcp(server: McpServerConfig): Promise<void> {
    await rpc.call('ext.saveMcp', server)
    await loadMcps()
    useAppStore().showToast(`MCP「${server.name}」已保存`)
  }

  async function toggleMcp(name: string, enabled: boolean): Promise<void> {
    await rpc.call('ext.toggleMcp', { name, enabled })
    await loadMcps()
  }

  async function deleteMcp(name: string): Promise<void> {
    await rpc.call('ext.deleteMcp', { name })
    await loadMcps()
    useAppStore().showToast(`已删除 MCP「${name}」`)
  }

  async function importMcpJson(jsonText: string): Promise<void> {
    await rpc.call('ext.importMcpJson', { json: jsonText })
    await loadMcps()
    useAppStore().showToast('已导入 mcp.json')
  }

  async function testMcp(name: string): Promise<void> {
    const target = mcps.value.find((m) => m.name === name)
    try {
      const res = await rpc.call<{ ok?: boolean; status?: string; tools?: string[]; error?: string }>('ext.testMcp', { name })
      if (target) {
        target.status = res?.ok === false ? 'error' : 'connected'
        target.tools = res?.tools ?? target.tools
        target.error = res?.error
      }
      useAppStore().showToast(res?.ok === false ? `MCP「${name}」连接失败` : `MCP「${name}」连接正常（${res?.tools?.length ?? 0} 个工具）`)
    } catch (err) {
      if (target) {
        target.status = 'error'
        target.error = err instanceof Error ? err.message : '连接失败'
      }
      useAppStore().showToast(`MCP「${name}」测试失败`)
    }
  }

  async function loadMarketplace(): Promise<void> {
    loading.value = true
    try {
      const res = await rpc.call<{ items?: MarketplaceItem[] } | MarketplaceItem[]>('ext.getMarketplace')
      marketplaceItems.value = Array.isArray(res) ? res : (res?.items ?? [])
    } catch {
      // ignore
    } finally {
      loading.value = false
    }
  }

  async function installMarketplaceItem(item: MarketplaceItem): Promise<void> {
    await rpc.call('ext.installMarketplaceItem', { id: item.id, item })
    item.installed = true
    await Promise.allSettled([loadSkills(), loadExperts(), loadMcps(), loadQuickCommands()])
    useAppStore().showToast(`已安装「${item.name}」`)
  }

  async function loadQuickCommands(category?: string, subCategory?: string, query?: string): Promise<void> {
    try {
      const res = await rpc.call<QuickCommandItemDto[]>('ext.listQuickCommands', {
        category: category || null,
        subCategory: subCategory || null,
        query: query || null,
      })
      if (Array.isArray(res)) {
        quickCommands.value = res
      }
    } catch {
      // ignore in standalone preview
    }
  }

  async function loadPlugins(): Promise<void> {
    try {
      const res = await rpc.call<CapabilityPackInfo[]>('ext.listPlugins')
      if (Array.isArray(res)) {
        plugins.value = res
      }
    } catch {
      // ignore in standalone preview
    }
  }

  async function installBuiltInPack(builtInPackId: string): Promise<CapabilityPackInfo | null> {
    const installed = await rpc.call<CapabilityPackInfo>('ext.installPlugin', { builtInPackId })
    await refreshAll()
    useAppStore().showToast(`已安装能力套件「${installed?.name || builtInPackId}」`)
    return installed ?? null
  }

  async function installPluginFromDir(sourceDir: string): Promise<CapabilityPackInfo | null> {
    const installed = await rpc.call<CapabilityPackInfo>('ext.installPlugin', { sourceDir })
    await refreshAll()
    useAppStore().showToast(`已导入插件「${installed?.name || sourceDir}」`)
    return installed ?? null
  }

  async function togglePlugin(id: string, enabled: boolean): Promise<void> {
    await rpc.call('ext.togglePlugin', { id, enabled })
    await refreshAll()
    useAppStore().showToast(enabled ? '已启用能力套件' : '已停用能力套件')
  }

  async function uninstallPlugin(id: string): Promise<void> {
    await rpc.call('ext.uninstallPlugin', { id })
    await refreshAll()
    useAppStore().showToast('已卸载能力套件')
  }

  async function trustPluginHooks(id: string, sha256Hash?: string | null): Promise<CapabilityPackInfo | null> {
    const payload: PluginTrustHooksRequest = sha256Hash ? { id, sha256Hash } : { id }
    const updated = await rpc.call<CapabilityPackInfo>('ext.trustPluginHooks', payload)
    await refreshAll()
    useAppStore().showToast(`已授信并启用「${updated?.name || id}」的命令 Hook 与 MCP`)
    return updated ?? null
  }

  async function refreshAll(): Promise<void> {
    await Promise.allSettled([loadSkills(), loadExperts(), loadCustomAgents(), loadMcps(), loadMarketplace(), loadQuickCommands(), loadPlugins()])
  }

  return {
    skills,
    experts,
    customAgents,
    expertSeeds,
    seedCategories,
    mcps,
    marketplaceItems,
    quickCommands,
    plugins,
    loading,
    loadSkills,
    getSkillContent,
    saveSkill,
    deleteSkill,
    loadExperts,
    loadCustomAgents,
    saveCustomAgent,
    deleteCustomAgent,
    saveExpert,
    deleteExpert,
    loadExpertSeeds,
    installExpertSeed,
    resolveExpertName,
    ensureExpertCatalogLoaded,
    loadMcps,
    saveMcp,
    toggleMcp,
    deleteMcp,
    importMcpJson,
    testMcp,
    loadMarketplace,
    installMarketplaceItem,
    loadQuickCommands,
    loadPlugins,
    installBuiltInPack,
    installPluginFromDir,
    togglePlugin,
    uninstallPlugin,
    trustPluginHooks,
    refreshAll,
  }
})
