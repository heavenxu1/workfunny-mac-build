<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Activity, AlertTriangle, Check, Download, FileJson, Package, Plug, Plus, Search, ShieldCheck, Store, Trash2, Wrench, X } from 'lucide-vue-next'
import { useAppStore } from '@/stores/app'
import { useExtensionsStore } from '@/stores/extensions'
import type { CapabilityPackInfo, MarketplaceItem, McpServerConfig } from '@/bridge/types'

const appStore = useAppStore()
const extStore = useExtensionsStore()

const activeSection = ref<'mcp' | 'packs' | 'market'>('mcp')
const marketFilter = ref<'all' | 'mcp' | 'skill' | 'expert'>('all')
const marketSearch = ref('')
const pluginImportOpen = ref(false)
const pluginSourceDir = ref('')
const trustModalOpen = ref(false)
const activeTrustPack = ref<CapabilityPackInfo | null>(null)
const trustSubmitting = ref(false)

const mcpModalOpen = ref(false)
const importModalOpen = ref(false)
const importJsonText = ref('{\n  "mcpServers": {\n    "example": {\n      "command": "npx",\n      "args": ["-y", "@modelcontextprotocol/server-everything"]\n    }\n  }\n}')

const mcpTemplateModalOpen = ref(false)
const activeTemplateItem = ref<MarketplaceItem | null>(null)
const templateBaseConfig = ref<McpServerConfig | null>(null)
const templateFieldValues = ref<Record<string, string>>({})
const templateInstalling = ref(false)

const mcpForm = ref<{
  name: string
  transport: 'stdio' | 'sse' | 'http'
  command: string
  argsText: string
  url: string
}>({
  name: '',
  transport: 'stdio',
  command: '',
  argsText: '',
  url: '',
})

onMounted(() => {
  void extStore.loadMcps()
  void extStore.loadPlugins()
  void extStore.loadMarketplace()
})

async function handleInstallPack(pack: CapabilityPackInfo): Promise<void> {
  if (pack.installed) {
    await extStore.togglePlugin(pack.id, !pack.enabled)
  } else {
    await extStore.installBuiltInPack(pack.id)
  }
}

async function submitImportPluginDir(): Promise<void> {
  const dir = pluginSourceDir.value.trim()
  if (!dir) return
  await extStore.installPluginFromDir(dir)
  pluginImportOpen.value = false
  pluginSourceDir.value = ''
}

function packNeedsTrust(pack: CapabilityPackInfo): boolean {
  return pack.installed && (!pack.hooksTrusted || Boolean(pack.trustWarning))
}

function packTrustBadgeLabel(pack: CapabilityPackInfo): string {
  if (pack.hasCommandHooks && pack.mcps.length > 0) {
    return 'Hook 与 MCP 待授信'
  }
  if (pack.hasCommandHooks) {
    return '命令 Hook 待授信'
  }
  if (pack.mcps.length > 0) {
    return 'MCP 待授信'
  }
  return 'Hook 待授信'
}

function extractSingleSha256(warning?: string | null): string | null {
  if (!warning) return null
  const matches = [...warning.matchAll(/SHA-256:\s*([a-f0-9]{64})/gi)].map((m) => m[1])
  const unique = [...new Set(matches.map((h) => h.toLowerCase()))]
  return unique.length === 1 ? unique[0] : null
}

function openTrustModal(pack: CapabilityPackInfo): void {
  activeTrustPack.value = pack
  trustModalOpen.value = true
}

async function confirmTrustPack(): Promise<void> {
  const pack = activeTrustPack.value
  if (!pack || trustSubmitting.value) return
  trustSubmitting.value = true
  try {
    const digest = extractSingleSha256(pack.trustWarning)
    await extStore.trustPluginHooks(pack.id, digest)
    trustModalOpen.value = false
    activeTrustPack.value = null
  } finally {
    trustSubmitting.value = false
  }
}

const filteredMarket = computed(() => {
  const q = marketSearch.value.trim().toLowerCase()
  return extStore.marketplaceItems.filter((item) => {
    if (marketFilter.value !== 'all' && item.kind !== marketFilter.value) return false
    if (!q) return true
    return (
      item.name.toLowerCase().includes(q) ||
      item.description.toLowerCase().includes(q) ||
      (item.category || '').toLowerCase().includes(q) ||
      (item.tags || []).some((t) => t.toLowerCase().includes(q))
    )
  })
})

function openNewMcp(): void {
  mcpForm.value = { name: '', transport: 'stdio', command: '', argsText: '', url: '' }
  mcpModalOpen.value = true
}

function parseTemplatePayload(item: MarketplaceItem): McpServerConfig | null {
  try {
    if (item.payload && typeof item.payload === 'object') {
      return item.payload as McpServerConfig
    }
    if (item.payloadJson) {
      return JSON.parse(item.payloadJson) as McpServerConfig
    }
  } catch {
    return null
  }
  return null
}

function handleMarketplaceInstall(item: MarketplaceItem): void {
  if (item.kind === 'mcp' && item.configSchema && item.configSchema.length > 0) {
    const parsed = parseTemplatePayload(item)
    if (parsed) {
      activeTemplateItem.value = item
      templateBaseConfig.value = parsed
      const values: Record<string, string> = {}
      for (const param of item.configSchema) {
        values[param.key] = param.defaultValue ?? parsed.env?.[param.key] ?? ''
      }
      templateFieldValues.value = values
      mcpTemplateModalOpen.value = true
      return
    }
  }
  void extStore.installMarketplaceItem(item)
}

async function submitTemplateInstall(runHealthTest: boolean): Promise<void> {
  const item = activeTemplateItem.value
  const base = templateBaseConfig.value
  if (!item || !base) return

  templateInstalling.value = true
  try {
    const env: Record<string, string> = { ...(base.env ?? {}) }
    let args = [...(base.args ?? [])]
    let url = base.url

    for (const param of item.configSchema ?? []) {
      const val = (templateFieldValues.value[param.key] ?? '').trim()
      if (param.target === 'arg') {
        args = args.map((a) => a.replace(`\${${param.key}}`, val))
        if (val && !base.args?.some((a) => a.includes(`\${${param.key}}`))) {
          if (param.key === 'WORKSPACE_DIR' && args.length > 0 && args[args.length - 1] === '.') {
            args[args.length - 1] = val
          }
        }
      } else if (param.target === 'url' && url) {
        url = url.replace(`\${${param.key}}`, val)
      } else {
        env[param.key] = val
      }
    }

    const payload: McpServerConfig = {
      name: base.name,
      transport: base.transport || 'stdio',
      command: base.command,
      args,
      env,
      url,
      enabled: true,
    }

    await extStore.saveMcp(payload)
    item.installed = true
    mcpTemplateModalOpen.value = false
    activeSection.value = 'mcp'
    if (runHealthTest) {
      await extStore.testMcp(payload.name)
    }
  } finally {
    templateInstalling.value = false
  }
}

async function submitMcp(): Promise<void> {
  if (!mcpForm.value.name.trim()) return
  const payload: McpServerConfig = {
    name: mcpForm.value.name.trim(),
    transport: mcpForm.value.transport,
    command: mcpForm.value.transport === 'stdio' ? mcpForm.value.command.trim() : undefined,
    args:
      mcpForm.value.transport === 'stdio' && mcpForm.value.argsText.trim()
        ? mcpForm.value.argsText.trim().split(/\s+/)
        : undefined,
    url: mcpForm.value.transport !== 'stdio' ? mcpForm.value.url.trim() : undefined,
    enabled: true,
  }
  await extStore.saveMcp(payload)
  mcpModalOpen.value = false
}

async function submitImportJson(): Promise<void> {
  if (!importJsonText.value.trim()) return
  await extStore.importMcpJson(importJsonText.value)
  importModalOpen.value = false
}

function kindLabel(kind: MarketplaceItem['kind']): string {
  return kind === 'mcp' ? 'MCP' : kind === 'skill' ? '技能' : '专家'
}

async function confirmDeleteMcp(srv: McpServerConfig): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `移除 MCP 服务「${srv.name}」？`,
    message: '移除后对话将不再加载该 MCP 服务提供的工具，可随时重新添加。',
    confirmText: '确认移除',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await extStore.deleteMcp(srv.name)
  }
}

async function confirmUninstallPack(pack: CapabilityPackInfo): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `卸载能力套件「${pack.name}」？`,
    message: '卸载后该套件关联的技能、专家与快捷指令将被移除。',
    confirmText: '确认卸载',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await extStore.uninstallPlugin(pack.id)
  }
}
</script>

<template>
  <main class="view-page">
    <div class="view-header">
      <div>
        <h1 class="view-title">MCP 与插件市场</h1>
        <p class="view-sub">兼容 Claude / Cursor 标准 mcp.json，支持 stdio / SSE 与市场一键安装</p>
      </div>
      <div class="header-right">
        <div class="seg-tabs">
          <button type="button" class="seg-btn" :class="{ active: activeSection === 'mcp' }" @click="activeSection = 'mcp'">
            <Plug :size="13" />
            <span>MCP 服务 ({{ extStore.mcps.length }})</span>
          </button>
          <button type="button" class="seg-btn" :class="{ active: activeSection === 'packs' }" @click="activeSection = 'packs'">
            <Package :size="13" />
            <span>能力套件 ({{ extStore.plugins.length }})</span>
          </button>
          <button type="button" class="seg-btn" :class="{ active: activeSection === 'market' }" @click="activeSection = 'market'">
            <Store :size="13" />
            <span>发现市场</span>
          </button>
        </div>

        <template v-if="activeSection === 'packs'">
          <button type="button" class="primary-btn" @click="pluginImportOpen = true">
            <Plus :size="15" />
            <span>本地目录安装</span>
          </button>
        </template>

        <template v-if="activeSection === 'mcp'">
          <button type="button" class="ghost-btn" @click="importModalOpen = true">
            <FileJson :size="14" />
            <span>导入 mcp.json</span>
          </button>
          <button type="button" class="primary-btn" @click="openNewMcp">
            <Plus :size="15" />
            <span>添加 MCP</span>
          </button>
        </template>
      </div>
    </div>

    <!-- MCP List -->
    <div v-if="activeSection === 'mcp'" class="mcp-list">
      <div v-for="srv in extStore.mcps" :key="srv.name" class="mcp-card">
        <div class="mcp-info">
          <div class="mcp-title-row">
            <span class="mcp-name">{{ srv.name }}</span>
            <span class="transport-tag">{{ srv.transport || (srv.url ? 'sse' : 'stdio') }}</span>
            <span v-if="srv.status === 'connected'" class="status-ok">已连接</span>
            <span v-else-if="srv.status === 'error'" class="status-err">异常</span>
          </div>
          <div class="mcp-cmd">
            {{ srv.url || [srv.command, ...(srv.args || [])].filter(Boolean).join(' ') }}
          </div>
          <div v-if="srv.tools && srv.tools.length > 0" class="tool-chips">
            <span v-for="t in srv.tools.slice(0, 8)" :key="t" class="tool-chip">{{ t }}</span>
          </div>
        </div>

        <div class="mcp-actions">
          <button type="button" class="ghost-btn" @click="extStore.testMcp(srv.name)">
            <Activity :size="13" />
            <span>测试</span>
          </button>
          <button
            type="button"
            class="toggle-btn"
            :class="{ on: srv.enabled }"
            @click="extStore.toggleMcp(srv.name, !srv.enabled)"
          >
            {{ srv.enabled ? '已启用' : '已停用' }}
          </button>
          <button type="button" class="ghost-btn danger" title="移除 MCP 服务" @click="confirmDeleteMcp(srv)">
            <Trash2 :size="13" />
          </button>
        </div>
      </div>

      <div v-if="extStore.mcps.length === 0" class="empty-box">
        暂未配置 MCP Server，可点击「添加 MCP」或「导入 mcp.json」。
      </div>
    </div>

    <!-- Capability Packs -->
    <div v-else-if="activeSection === 'packs'" class="mcp-list">
      <div v-for="pack in extStore.plugins" :key="pack.id" class="mcp-card">
        <div class="mcp-info">
          <div class="mcp-title-row">
            <span class="mcp-name">{{ pack.name }}</span>
            <span class="transport-tag">v{{ pack.version }}</span>
            <span class="transport-tag">{{ pack.category }}</span>
            <span v-if="pack.installed && pack.enabled" class="status-ok">已启用</span>
            <span v-else-if="pack.installed" class="transport-tag">已停用</span>
            <span v-if="packNeedsTrust(pack)" class="status-err trust-badge">
              <AlertTriangle :size="11" /> {{ packTrustBadgeLabel(pack) }}
            </span>
          </div>
          <div class="mcp-cmd">{{ pack.description }}</div>
          <div v-if="pack.trustWarning" class="trust-warning-box">
            {{ pack.trustWarning }}
          </div>
          <div class="tool-chips">
            <span v-if="pack.experts.length" class="tool-chip">专家 {{ pack.experts.length }}</span>
            <span v-if="pack.skills.length" class="tool-chip">技能 {{ pack.skills.length }}</span>
            <span v-if="pack.mcps.length" class="tool-chip">MCP {{ pack.mcps.length }}</span>
            <span v-if="pack.quickCommandIds.length" class="tool-chip">快捷指令 {{ pack.quickCommandIds.length }}</span>
          </div>
        </div>

        <div class="mcp-actions">
          <button
            v-if="packNeedsTrust(pack)"
            type="button"
            class="primary-btn trust-btn"
            @click="openTrustModal(pack)"
          >
            <ShieldCheck :size="13" />
            <span>授信并启用</span>
          </button>
          <button
            type="button"
            class="toggle-btn"
            :class="{ on: pack.installed && pack.enabled }"
            @click="handleInstallPack(pack)"
          >
            {{ !pack.installed ? '一键安装' : (pack.enabled ? '已启用' : '已停用') }}
          </button>
          <button
            v-if="pack.installed && !pack.isBuiltIn"
            type="button"
            class="ghost-btn danger"
            title="卸载能力套件"
            @click="confirmUninstallPack(pack)"
          >
            <Trash2 :size="13" />
          </button>
        </div>
      </div>

      <div v-if="extStore.plugins.length === 0" class="empty-box">
        暂无可用能力套件。
      </div>
    </div>

    <!-- Marketplace -->
    <div v-else class="market-section">
      <div class="filter-bar">
        <button
          v-for="f in [
            { id: 'all', label: '全部' },
            { id: 'mcp', label: '中文生态 & MCP' },
            { id: 'skill', label: '技能' },
            { id: 'expert', label: '专家' },
          ]"
          :key="f.id"
          type="button"
          class="filter-pill"
          :class="{ active: marketFilter === f.id }"
          @click="marketFilter = f.id as any"
        >
          {{ f.label }}
        </button>

        <div class="market-search-box">
          <Search :size="13" class="search-icon" />
          <input v-model="marketSearch" type="text" placeholder="搜索腾讯文档、飞书、高德、PostgreSQL…" />
        </div>
      </div>

      <div class="card-grid">
        <div v-for="item in filteredMarket" :key="item.id" class="item-card">
          <div>
            <div class="mkt-top">
              <span class="mkt-kind">{{ item.category || kindLabel(item.kind) }}</span>
              <span v-if="item.author" class="mkt-author">{{ item.author }}</span>
            </div>
            <div class="mkt-name">{{ item.name }}</div>
            <div class="mkt-desc">{{ item.description }}</div>
          </div>

          <button
            type="button"
            class="install-btn"
            :disabled="item.installed && !(item.configSchema && item.configSchema.length > 0)"
            @click="handleMarketplaceInstall(item)"
          >
            <Check v-if="item.installed && !(item.configSchema && item.configSchema.length > 0)" :size="14" />
            <Wrench v-else-if="item.kind === 'mcp' && item.configSchema && item.configSchema.length > 0" :size="14" />
            <Download v-else :size="14" />
            <span>
              {{
                item.installed && !(item.configSchema && item.configSchema.length > 0)
                  ? '已安装'
                  : item.kind === 'mcp' && item.configSchema && item.configSchema.length > 0
                    ? '配置并安装'
                    : '一键安装'
              }}
            </span>
          </button>
        </div>
      </div>
    </div>

    <!-- Import local CapabilityPack directory Modal -->
    <Transition name="spring-pop">
      <div v-if="pluginImportOpen" class="modal-backdrop" @click.self="pluginImportOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>从本地目录安装能力套件</h3>
            <button type="button" class="icon-close" @click="pluginImportOpen = false"><X :size="16" /></button>
          </div>
          <p class="tpl-desc">支持 workfunny-plugin.json 与 .claude-plugin/plugin.json 格式插件包。</p>
          <div class="form-body">
            <label>插件目录绝对路径</label>
            <input v-model="pluginSourceDir" type="text" placeholder="例如 D:\plugins\my-pack" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="pluginImportOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitImportPluginDir">安装</button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Trust Plugin Hooks & MCP Modal -->
    <Transition name="spring-pop">
      <div v-if="trustModalOpen && activeTrustPack" class="modal-backdrop" @click.self="trustModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>授信第三方能力套件：{{ activeTrustPack.name }}</h3>
            <button type="button" class="icon-close" @click="trustModalOpen = false"><X :size="16" /></button>
          </div>
          <p class="tpl-desc">
            该能力套件包含需要本机执行的命令 Hook 或 MCP 服务，默认已隔离。请核对以下命令与 SHA-256 摘要后再确认授信：
          </p>
          <div class="trust-detail-card">
            <div class="trust-meta-row"><strong>ID:</strong> <code>{{ activeTrustPack.id }}</code></div>
            <div v-if="activeTrustPack.installDir" class="trust-meta-row"><strong>快照路径:</strong> <code>{{ activeTrustPack.installDir }}</code></div>
            <pre class="trust-warning-pre">{{ activeTrustPack.trustWarning }}</pre>
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" :disabled="trustSubmitting" @click="trustModalOpen = false">取消</button>
            <button type="button" class="primary-btn" :disabled="trustSubmitting" @click="confirmTrustPack">
              <ShieldCheck :size="14" />
              <span>{{ trustSubmitting ? '授信中…' : '确认授信并启用' }}</span>
            </button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Parameterized MCP Template Modal -->
    <Transition name="spring-pop">
      <div v-if="mcpTemplateModalOpen && activeTemplateItem" class="modal-backdrop" @click.self="mcpTemplateModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>配置 {{ activeTemplateItem.name }}</h3>
            <button type="button" class="icon-close" @click="mcpTemplateModalOpen = false"><X :size="16" /></button>
          </div>
          <p class="tpl-desc">{{ activeTemplateItem.description }}</p>
          <div class="form-body">
            <template v-for="param in activeTemplateItem.configSchema || []" :key="param.key">
              <label>
                {{ param.label }}
                <span v-if="param.required" class="req-star">*</span>
              </label>
              <input
                v-model="templateFieldValues[param.key]"
                :type="param.secret ? 'password' : 'text'"
                :placeholder="param.placeholder || param.key"
              />
            </template>
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="mcpTemplateModalOpen = false">取消</button>
            <button type="button" class="ghost-btn" :disabled="templateInstalling" @click="submitTemplateInstall(false)">
              仅写入 mcp.json
            </button>
            <button type="button" class="primary-btn" :disabled="templateInstalling" @click="submitTemplateInstall(true)">
              {{ templateInstalling ? '测活中…' : '保存并一键测活' }}
            </button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Add MCP Modal -->
    <Transition name="spring-pop">
      <div v-if="mcpModalOpen" class="modal-backdrop" @click.self="mcpModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>添加 MCP Server</h3>
            <button type="button" class="icon-close" @click="mcpModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <label>名称</label>
            <input v-model="mcpForm.name" type="text" placeholder="例如 filesystem" />
            <label>传输方式</label>
            <select v-model="mcpForm.transport">
              <option value="stdio">stdio（本地进程）</option>
              <option value="sse">SSE（远程服务）</option>
              <option value="http">Streamable HTTP</option>
            </select>
            <template v-if="mcpForm.transport === 'stdio'">
              <label>Command</label>
              <input v-model="mcpForm.command" type="text" placeholder="npx / uvx / python" />
              <label>Args（空格分隔）</label>
              <input v-model="mcpForm.argsText" type="text" placeholder="-y @modelcontextprotocol/server-filesystem D:\Work" />
            </template>
            <template v-else>
              <label>服务 URL</label>
              <input v-model="mcpForm.url" type="url" placeholder="https://example.com/mcp/sse" />
            </template>
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="mcpModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitMcp">保存</button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Import mcp.json Modal -->
    <Transition name="spring-pop">
      <div v-if="importModalOpen" class="modal-backdrop" @click.self="importModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>导入 mcp.json</h3>
            <button type="button" class="icon-close" @click="importModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <textarea v-model="importJsonText" rows="10" class="mono-area" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="importModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitImportJson">确认导入</button>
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

.header-right {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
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

.primary-btn:hover {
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

.mcp-list {
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.mcp-card {
  padding: 14px 16px;
  border-radius: 13px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 14px;
}

.mcp-info {
  min-width: 0;
  flex: 1;
}

.mcp-title-row {
  display: flex;
  align-items: center;
  gap: 8px;
}

.mcp-name {
  font-size: 14px;
  font-weight: 600;
}

.transport-tag {
  padding: 1px 7px;
  border-radius: 6px;
  font-size: 11px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.status-ok {
  font-size: 11px;
  color: var(--accent);
  font-weight: 600;
}

.status-err {
  font-size: 11px;
  color: var(--danger);
  font-weight: 600;
}

.mcp-cmd {
  margin-top: 4px;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.tool-chips {
  margin-top: 8px;
  display: flex;
  flex-wrap: wrap;
  gap: 5px;
}

.tool-chip {
  padding: 2px 7px;
  border-radius: 6px;
  font-size: 11px;
  background: var(--accent-soft);
  color: var(--accent);
  font-family: 'Cascadia Code', Consolas, monospace;
}

.mcp-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}

.toggle-btn {
  background: var(--bg-surface-hover);
  color: var(--text-muted);
}

.toggle-btn.on {
  background: var(--accent-soft);
  color: var(--accent);
}

.market-section {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.filter-bar {
  display: flex;
  gap: 6px;
}

.filter-pill {
  padding: 5px 13px;
  border-radius: 999px;
  font-size: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
}

.filter-pill.active {
  background: var(--accent-soft);
  border-color: var(--accent);
  color: var(--accent);
  font-weight: 600;
}

.card-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(260px, 1fr));
  gap: 12px;
}

.item-card {
  padding: 14px;
  border-radius: 13px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  justify-content: space-between;
  gap: 12px;
}

.mkt-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 6px;
}

.mkt-kind {
  padding: 2px 7px;
  border-radius: 6px;
  font-size: 11px;
  font-weight: 600;
  background: var(--accent-soft);
  color: var(--accent);
}

.mkt-author {
  font-size: 11px;
  color: var(--text-muted);
}

.mkt-name {
  font-size: 14px;
  font-weight: 600;
}

.mkt-desc {
  margin-top: 4px;
  font-size: 12px;
  color: var(--text-secondary);
}

.install-btn {
  width: 100%;
  height: 32px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 12.5px;
  font-weight: 500;
}

.install-btn:disabled {
  background: var(--bg-surface-hover);
  color: var(--text-muted);
  cursor: default;
}

.empty-box {
  padding: 36px;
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
.form-body select,
.form-body textarea {
  padding: 8px 10px;
  border-radius: 9px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  font-size: 13px;
  outline: none;
}

.mono-area {
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 12px;
}

.modal-foot {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.market-search-box {
  margin-left: auto;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 5px 10px;
  border-radius: 9px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  min-width: 240px;
}

.market-search-box input {
  flex: 1;
  border: none;
  background: transparent;
  outline: none;
  font-size: 12.5px;
  color: var(--text-primary);
}

.search-icon {
  color: var(--text-muted);
}

.tpl-desc {
  margin: 0;
  font-size: 12.5px;
  color: var(--text-secondary);
}

.req-star {
  color: var(--danger);
  margin-left: 2px;
}

.trust-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

.trust-warning-box {
  margin-top: 6px;
  padding: 6px 9px;
  border-radius: 8px;
  background: var(--danger-soft, rgba(220, 38, 38, 0.08));
  color: var(--danger);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  line-height: 1.45;
  white-space: pre-wrap;
  word-break: break-all;
}

.trust-detail-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.trust-meta-row {
  font-size: 12px;
  color: var(--text-secondary);
  word-break: break-all;
}

.trust-warning-pre {
  margin: 0;
  padding: 10px 12px;
  border-radius: 10px;
  background: var(--bg-surface-hover);
  border: 1px solid var(--border-subtle);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  line-height: 1.5;
  color: var(--text-primary);
  white-space: pre-wrap;
  word-break: break-all;
  max-height: 220px;
  overflow-y: auto;
}
</style>
