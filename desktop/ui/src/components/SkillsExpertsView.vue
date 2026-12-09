<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Copy, MessageSquarePlus, Pencil, Plus, Search, Sparkles, Trash2, Users, X } from 'lucide-vue-next'
import ExpertAvatar from './ExpertAvatar.vue'
import { useAppStore } from '@/stores/app'
import { useChatStore } from '@/stores/chat'
import { useExtensionsStore } from '@/stores/extensions'
import { useWorkspaceStore } from '@/stores/workspace'
import type { CustomAgentDto, ExpertPreset, ExpertSeed, SkillItem } from '@/bridge/types'

const appStore = useAppStore()
const chatStore = useChatStore()
const extStore = useExtensionsStore()
const workspaceStore = useWorkspaceStore()

const activeTab = ref<'skills' | 'experts' | 'custom-agents' | 'seed-library'>('seed-library')
const selectedSeedCategory = ref<string>('all')
const seedSearchQuery = ref('')

const skillModalOpen = ref(false)
const skillForm = ref<SkillItem>({ name: '', description: '', content: '' })

const expertModalOpen = ref(false)
const expertForm = ref<Partial<ExpertPreset>>({
  id: '',
  name: '',
  description: '',
  systemPrompt: '',
  defaultModel: 'glm-5.3-high',
})

const customAgentModalOpen = ref(false)
const customAgentEditingId = ref<string | null>(null)
const customAgentForm = ref({
  id: '',
  name: '',
  description: '',
  systemPrompt: '',
  scope: 'workspace' as 'global' | 'workspace',
  workspaceScope: 'readonly' as 'readonly' | 'write',
  modelTier: 'inherit',
  maxSteps: 15,
  allowedPathsText: '',
  allowedToolsText: '',
  disallowedToolsText: '',
  bashAllowText: '',
  bashDenyText: '',
  bashAskText: '',
})

function splitCommaOrLines(raw: string): string[] | undefined {
  const items = raw
    .split(/[\r\n,]+/)
    .map((s) => s.trim())
    .filter(Boolean)
  return items.length > 0 ? items : undefined
}

function openNewCustomAgent(): void {
  customAgentEditingId.value = null
  customAgentForm.value = {
    id: '',
    name: '',
    description: '',
    systemPrompt: '',
    scope: workspaceStore.activeWorkspace ? 'workspace' : 'global',
    workspaceScope: 'readonly',
    modelTier: 'inherit',
    maxSteps: 15,
    allowedPathsText: '',
    allowedToolsText: '',
    disallowedToolsText: '',
    bashAllowText: '',
    bashDenyText: '',
    bashAskText: '',
  }
  customAgentModalOpen.value = true
}

function openEditCustomAgent(agent: CustomAgentDto): void {
  customAgentEditingId.value = agent.id
  customAgentForm.value = {
    id: agent.id,
    name: agent.name,
    description: agent.description || '',
    systemPrompt: agent.systemPrompt || '',
    scope: agent.source === 'workspace' ? 'workspace' : 'global',
    workspaceScope: agent.workspaceScope === 'write' ? 'write' : 'readonly',
    modelTier: agent.modelTier || 'inherit',
    maxSteps: agent.maxSteps ?? 15,
    allowedPathsText: (agent.allowedPaths ?? []).join(', '),
    allowedToolsText: (agent.allowedTools ?? []).join(', '),
    disallowedToolsText: (agent.disallowedTools ?? []).join(', '),
    bashAllowText: (agent.bash?.allow ?? []).join(', '),
    bashDenyText: (agent.bash?.deny ?? []).join(', '),
    bashAskText: (agent.bash?.ask ?? []).join(', '),
  }
  customAgentModalOpen.value = true
}

async function submitCustomAgent(): Promise<void> {
  const id = customAgentForm.value.id.trim()
  const name = customAgentForm.value.name.trim() || id
  if (!id) {
    appStore.showToast('请填写子Agent ID（例如 docs-auditor）')
    return
  }

  const allow = splitCommaOrLines(customAgentForm.value.bashAllowText)
  const deny = splitCommaOrLines(customAgentForm.value.bashDenyText)
  const ask = splitCommaOrLines(customAgentForm.value.bashAskText)
  const bash = allow || deny || ask ? { allow, deny, ask } : null

  try {
    await extStore.saveCustomAgent({
      id,
      name,
      description: customAgentForm.value.description.trim(),
      systemPrompt: customAgentForm.value.systemPrompt.trim(),
      scope: customAgentForm.value.scope,
      workspaceRoot: workspaceStore.activeWorkspace?.path,
      workspaceScope: customAgentForm.value.workspaceScope,
      modelTier: customAgentForm.value.modelTier,
      maxSteps: customAgentForm.value.maxSteps > 0 ? customAgentForm.value.maxSteps : 15,
      allowedPaths: splitCommaOrLines(customAgentForm.value.allowedPathsText),
      allowedTools: splitCommaOrLines(customAgentForm.value.allowedToolsText),
      disallowedTools: splitCommaOrLines(customAgentForm.value.disallowedToolsText),
      bash,
    })
    customAgentModalOpen.value = false
  } catch (err) {
    appStore.showToast(`保存失败：${err instanceof Error ? err.message : String(err)}`)
  }
}

async function startChatWithCustomAgent(agent: CustomAgentDto): Promise<void> {
  await chatStore.createSession(`${agent.name} · 对话`, agent.id, { expertName: agent.name })
  appStore.activeView = 'chat'
}

async function confirmDeleteCustomAgent(agent: CustomAgentDto): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: '删除子Agent',
    message: `确定删除子Agent「${agent.name}」(${agent.id}.json) 吗？`,
    confirmText: '删除',
    danger: true,
  })
  if (ok) {
    await extStore.deleteCustomAgent(
      agent.id,
      agent.source === 'workspace' ? 'workspace' : 'global',
      workspaceStore.activeWorkspace?.path,
    )
  }
}

onMounted(() => {
  void extStore.loadSkills()
  void extStore.loadExperts()
  void extStore.loadCustomAgents(workspaceStore.activeWorkspace?.path)
  void extStore.loadExpertSeeds()
})

const filteredSeeds = computed(() => {
  const q = seedSearchQuery.value.trim().toLowerCase()
  return extStore.expertSeeds.filter((seed) => {
    if (selectedSeedCategory.value !== 'all' && seed.category !== selectedSeedCategory.value) {
      return false
    }
    if (!q) return true
    return (
      seed.name.toLowerCase().includes(q) ||
      seed.description.toLowerCase().includes(q) ||
      seed.category.toLowerCase().includes(q) ||
      (seed.tags || []).some((t) => t.toLowerCase().includes(q))
    )
  })
})

async function useSeedInChat(seed: ExpertSeed): Promise<void> {
  await extStore.installExpertSeed(seed.id, false)
  await chatStore.createSession(`${seed.name} · 对话`, seed.id, { expertName: seed.name })
  appStore.activeView = 'chat'
  appStore.showToast(`已切换至专家「${seed.name}」`)
}

async function cloneAndEditSeed(seed: ExpertSeed): Promise<void> {
  const cloned = await extStore.installExpertSeed(seed.id, true)
  if (cloned) {
    openEditExpert(cloned)
  }
}

function openNewSkill(): void {
  skillForm.value = { name: '', description: '', content: '# 新技能\n\n在此编写操作规范与工作流…' }
  skillModalOpen.value = true
}

async function openEditSkill(skill: SkillItem): Promise<void> {
  const content = skill.content || (await extStore.getSkillContent(skill.name))
  skillForm.value = { ...skill, content }
  skillModalOpen.value = true
}

async function submitSkill(): Promise<void> {
  if (!skillForm.value.name.trim()) return
  await extStore.saveSkill({
    name: skillForm.value.name.trim(),
    description: skillForm.value.description.trim(),
    content: skillForm.value.content || '',
  })
  skillModalOpen.value = false
}

function openNewExpert(): void {
  expertForm.value = {
    id: '',
    name: '',
    description: '',
    systemPrompt: '',
    defaultModel: 'glm-5.3-high',
  }
  expertModalOpen.value = true
}

function openEditExpert(exp: ExpertPreset): void {
  expertForm.value = { ...exp }
  expertModalOpen.value = true
}

async function submitExpert(): Promise<void> {
  if (!expertForm.value.name?.trim()) return
  await extStore.saveExpert(expertForm.value)
  expertModalOpen.value = false
}

async function startChatWithExpert(exp: ExpertPreset): Promise<void> {
  await chatStore.createSession(`${exp.name} · 对话`, exp.id, { expertName: exp.name })
  appStore.activeView = 'chat'
}

async function confirmDeleteSkill(skill: SkillItem): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `删除技能「/${skill.name}」？`,
    message: '删除后该本地技能包文件将被移除，已生成对话不受影响。',
    confirmText: '确认删除',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await extStore.deleteSkill(skill.name)
  }
}

async function confirmDeleteExpert(exp: ExpertPreset): Promise<void> {
  const ok = await appStore.requestConfirm({
    title: `删除专家预设「${exp.name}」？`,
    message: '删除后该自定义专家配置将无法恢复。',
    confirmText: '确认删除',
    cancelText: '取消',
    danger: true,
  })
  if (ok) {
    await extStore.deleteExpert(exp.id)
  }
}
</script>

<template>
  <main class="view-page">
    <div class="view-header">
      <div>
        <h1 class="view-title">技能与专家</h1>
        <p class="view-sub">管理本地 SKILL.md 技能包与可复用专家预设</p>
      </div>
      <div class="header-right">
        <div class="seg-tabs">
          <button type="button" class="seg-btn" :class="{ active: activeTab === 'seed-library' }" @click="activeTab = 'seed-library'">
            <Users :size="13" />
            <span>行业专家库 ({{ extStore.expertSeeds.length }})</span>
          </button>
          <button type="button" class="seg-btn" :class="{ active: activeTab === 'experts' }" @click="activeTab = 'experts'">
            我的专家 ({{ extStore.experts.length }})
          </button>
          <button type="button" class="seg-btn" :class="{ active: activeTab === 'custom-agents' }" @click="activeTab = 'custom-agents'">
            子Agent / 权限 ({{ extStore.customAgents.length }})
          </button>
          <button type="button" class="seg-btn" :class="{ active: activeTab === 'skills' }" @click="activeTab = 'skills'">
            技能 ({{ extStore.skills.length }})
          </button>
        </div>
        <button v-if="activeTab === 'skills'" type="button" class="primary-btn" @click="openNewSkill">
          <Plus :size="15" />
          <span>新建技能</span>
        </button>
        <button v-else-if="activeTab === 'custom-agents'" type="button" class="primary-btn" @click="openNewCustomAgent">
          <Plus :size="15" />
          <span>新建子Agent</span>
        </button>
        <button v-else type="button" class="primary-btn" @click="openNewExpert">
          <Plus :size="15" />
          <span>新建专家</span>
        </button>
      </div>
    </div>

    <!-- 100+ Industry Expert Seed Library -->
    <div v-if="activeTab === 'seed-library'" class="seed-library-wrap">
      <div class="seed-filter-bar">
        <div class="seed-cats">
          <button
            type="button"
            class="cat-pill"
            :class="{ active: selectedSeedCategory === 'all' }"
            @click="selectedSeedCategory = 'all'"
          >
            全部 ({{ extStore.expertSeeds.length }})
          </button>
          <button
            v-for="cat in extStore.seedCategories"
            :key="cat"
            type="button"
            class="cat-pill"
            :class="{ active: selectedSeedCategory === cat }"
            @click="selectedSeedCategory = cat"
          >
            {{ cat }}
          </button>
        </div>
        <div class="seed-search">
          <Search :size="13" class="search-icon" />
          <input v-model="seedSearchQuery" type="text" placeholder="秒搜行业专家、职能、标签…" />
        </div>
      </div>

      <div class="card-grid">
        <div v-for="seed in filteredSeeds" :key="seed.id" class="item-card">
          <div>
            <div class="seed-cat-tag">{{ seed.category }}</div>
            <div class="card-top">
              <ExpertAvatar :id="seed.id" :name="seed.name" :category="seed.category" :tags="seed.tags" :size="40" />
              <div class="card-title-wrap">
                <div class="card-title">{{ seed.name }}</div>
                <div class="card-desc">{{ seed.description }}</div>
              </div>
            </div>
          </div>
          <div class="card-actions">
            <button type="button" class="accent-btn" @click="useSeedInChat(seed)">
              <MessageSquarePlus :size="13" />
              <span>设为对话专家</span>
            </button>
            <button type="button" class="ghost-btn" title="克隆并微调提示词" @click="cloneAndEditSeed(seed)">
              <Copy :size="13" />
              <span>克隆微调</span>
            </button>
          </div>
        </div>
        <div v-if="filteredSeeds.length === 0" class="empty-box">未找到匹配的行业专家，请尝试其他关键词。</div>
      </div>
    </div>

    <div v-else-if="activeTab === 'skills'" class="card-grid">
      <div v-for="skill in extStore.skills" :key="skill.name" class="item-card">
        <div class="card-top">
          <div class="card-icon"><Sparkles :size="16" /></div>
          <div class="card-title-wrap">
            <div class="card-title">/{{ skill.name }}</div>
            <div class="card-desc">{{ skill.description || '无描述' }}</div>
          </div>
        </div>
        <div class="card-actions">
          <button type="button" class="ghost-btn" @click="openEditSkill(skill)">
            <Pencil :size="13" />
            <span>查看 / 编辑</span>
          </button>
          <button type="button" class="ghost-btn danger" title="删除技能" @click="confirmDeleteSkill(skill)">
            <Trash2 :size="13" />
          </button>
        </div>
      </div>
      <div v-if="extStore.skills.length === 0" class="empty-box">暂无已安装技能，点击右上角「新建技能」或前往市场安装。</div>
    </div>

    <div v-else-if="activeTab === 'custom-agents'" class="card-grid">
      <div v-for="agent in extStore.customAgents" :key="`${agent.source}:${agent.id}`" class="item-card">
        <div>
          <div class="seed-cat-tag">
            {{ agent.source === 'workspace' ? '工作区 .workfunny/agents' : '全局子Agent' }}
            · {{ agent.workspaceScope === 'write' ? '可写' : '只读' }}
          </div>
          <div class="card-top">
            <ExpertAvatar :id="agent.id" :name="agent.name" :size="40" />
            <div class="card-title-wrap">
              <div class="card-title">{{ agent.name }} <span class="agent-id-sub">@{{ agent.id }}</span></div>
              <div class="card-desc">{{ agent.description || '无描述' }}</div>
              <div v-if="agent.allowedPaths?.length" class="agent-meta-line">目录限制: {{ agent.allowedPaths.join(', ') }}</div>
              <div v-if="agent.bash?.allow?.length || agent.bash?.deny?.length" class="agent-meta-line">
                Bash: {{ agent.bash?.allow?.length ? `允许[${agent.bash.allow.join(', ')}]` : '' }}
                {{ agent.bash?.deny?.length ? `禁止[${agent.bash.deny.join(', ')}]` : '' }}
              </div>
            </div>
          </div>
        </div>
        <div class="card-actions">
          <button type="button" class="accent-btn" @click="startChatWithCustomAgent(agent)">
            <MessageSquarePlus :size="13" />
            <span>设为对话专家</span>
          </button>
          <button type="button" class="ghost-btn" @click="openEditCustomAgent(agent)">
            <Pencil :size="13" />
          </button>
          <button type="button" class="ghost-btn danger" title="删除子Agent" @click="confirmDeleteCustomAgent(agent)">
            <Trash2 :size="13" />
          </button>
        </div>
      </div>
      <div v-if="extStore.customAgents.length === 0" class="empty-box">
        暂无 JSON 子Agent，点击右上角「新建子Agent」或在工作区 `.workfunny/agents/*.json` 中定义。
      </div>
    </div>

    <div v-else class="card-grid">
      <div v-for="exp in extStore.experts" :key="exp.id" class="item-card">
        <div class="card-top">
          <ExpertAvatar :id="exp.id" :name="exp.name" :size="40" />
          <div class="card-title-wrap">
            <div class="card-title">{{ exp.name }}</div>
            <div class="card-desc">{{ exp.description || '无描述' }}</div>
          </div>
        </div>
        <div class="card-actions">
          <button type="button" class="accent-btn" @click="startChatWithExpert(exp)">
            <MessageSquarePlus :size="13" />
            <span>用此专家新建对话</span>
          </button>
          <button type="button" class="ghost-btn" @click="openEditExpert(exp)">
            <Pencil :size="13" />
          </button>
          <button type="button" class="ghost-btn danger" title="删除专家" @click="confirmDeleteExpert(exp)">
            <Trash2 :size="13" />
          </button>
        </div>
      </div>
      <div v-if="extStore.experts.length === 0" class="empty-box">暂无专家预设，点击右上角「新建专家」或前往市场安装。</div>
    </div>

    <!-- Skill Editor Modal -->
    <Transition name="spring-pop">
      <div v-if="skillModalOpen" class="modal-backdrop" @click.self="skillModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>编辑技能 (SKILL.md)</h3>
            <button type="button" class="icon-close" @click="skillModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <label>技能标识（目录名）</label>
            <input v-model="skillForm.name" type="text" placeholder="例如 code-review" />
            <label>简短描述</label>
            <input v-model="skillForm.description" type="text" placeholder="一句话说明技能用途" />
            <label>Markdown 指令正文</label>
            <textarea v-model="skillForm.content" rows="8" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="skillModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitSkill">保存技能</button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Expert Editor Modal -->
    <Transition name="spring-pop">
      <div v-if="expertModalOpen" class="modal-backdrop" @click.self="expertModalOpen = false">
        <div class="modal-card liquid-glass">
          <div class="modal-head">
            <h3>{{ expertForm.id ? '编辑专家预设' : '新建专家预设' }}</h3>
            <button type="button" class="icon-close" @click="expertModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <label>专家名称</label>
            <input v-model="expertForm.name" type="text" placeholder="例如 .NET 全栈架构师" />
            <label>简介</label>
            <input v-model="expertForm.description" type="text" placeholder="适用场景与专长" />
            <label>System Prompt</label>
            <textarea v-model="expertForm.systemPrompt" rows="6" placeholder="设定专家角色、输出规范与约束…" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="expertModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitExpert">保存专家</button>
          </div>
        </div>
      </div>
    </Transition>

    <!-- Custom Subagent (JSON) Editor Modal -->
    <Transition name="spring-pop">
      <div v-if="customAgentModalOpen" class="modal-backdrop" @click.self="customAgentModalOpen = false">
        <div class="modal-card modal-card-wide liquid-glass">
          <div class="modal-head">
            <h3>{{ customAgentEditingId ? '编辑子Agent / 权限专家' : '新建子Agent / 权限专家' }}</h3>
            <button type="button" class="icon-close" @click="customAgentModalOpen = false"><X :size="16" /></button>
          </div>
          <div class="form-body">
            <div class="form-row-2">
              <div>
                <label>子Agent ID（文件名）</label>
                <input v-model="customAgentForm.id" type="text" :disabled="Boolean(customAgentEditingId)" placeholder="例如 docs-auditor" />
              </div>
              <div>
                <label>保存位置</label>
                <select v-model="customAgentForm.scope" :disabled="Boolean(customAgentEditingId)">
                  <option value="workspace" :disabled="!workspaceStore.activeWorkspace">当前工作区 (.workfunny/agents/)</option>
                  <option value="global">全局配置 (所有项目可用)</option>
                </select>
              </div>
            </div>
            <div class="form-row-2">
              <div>
                <label>显示名称</label>
                <input v-model="customAgentForm.name" type="text" placeholder="例如 文档审查专员" />
              </div>
              <div>
                <label>简介</label>
                <input v-model="customAgentForm.description" type="text" placeholder="主控调度和 @ 列表展示用" />
              </div>
            </div>
            <div class="form-row-3">
              <div>
                <label>读写范围</label>
                <select v-model="customAgentForm.workspaceScope">
                  <option value="readonly">只读 (readonly)</option>
                  <option value="write">可写 (write)</option>
                </select>
              </div>
              <div>
                <label>模型档位</label>
                <select v-model="customAgentForm.modelTier">
                  <option value="inherit">继承主对话 (inherit)</option>
                  <option value="fast">快速 (fast)</option>
                  <option value="balanced">均衡 (balanced)</option>
                  <option value="strong">强力 (strong)</option>
                </select>
              </div>
              <div>
                <label>最大步数</label>
                <input v-model.number="customAgentForm.maxSteps" type="number" min="1" max="60" />
              </div>
            </div>
            <label>限定目录 allowedPaths（逗号或换行分隔，留空不限制）</label>
            <input v-model="customAgentForm.allowedPathsText" type="text" placeholder="例如 docs/, src/api/" />
            <div class="form-row-2">
              <div>
                <label>工具白名单 allowedTools（留空不限）</label>
                <input v-model="customAgentForm.allowedToolsText" type="text" placeholder="例如 read_file, list_dir, rg_search, run_command" />
              </div>
              <div>
                <label>工具黑名单 disallowedTools</label>
                <input v-model="customAgentForm.disallowedToolsText" type="text" placeholder="例如 write_file, edit_file" />
              </div>
            </div>
            <div class="form-row-3">
              <div>
                <label>Bash 允许命令 (allow)</label>
                <input v-model="customAgentForm.bashAllowText" type="text" placeholder="例如 git status, git diff*" />
              </div>
              <div>
                <label>Bash 禁止命令 (deny)</label>
                <input v-model="customAgentForm.bashDenyText" type="text" placeholder="例如 Remove-Item*, curl*" />
              </div>
              <div>
                <label>Bash 需确认命令 (ask)</label>
                <input v-model="customAgentForm.bashAskText" type="text" placeholder="例如 git push*" />
              </div>
            </div>
            <label>System Prompt</label>
            <textarea v-model="customAgentForm.systemPrompt" rows="4" placeholder="设定该子Agent的职责、规范与输出要求…" />
          </div>
          <div class="modal-foot">
            <button type="button" class="ghost-btn" @click="customAgentModalOpen = false">取消</button>
            <button type="button" class="primary-btn" @click="submitCustomAgent">保存子Agent</button>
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
  gap: 10px;
}

.seg-tabs {
  display: flex;
  gap: 3px;
  padding: 3px;
  border-radius: 10px;
  background: var(--bg-surface-hover);
}

.seg-btn {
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
.accent-btn,
.ghost-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 7px 12px;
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

.accent-btn {
  background: var(--accent-soft);
  color: var(--accent);
}

.accent-btn:hover {
  background: var(--accent);
  color: var(--text-on-accent);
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

.card-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(280px, 1fr));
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

.card-top {
  display: flex;
  gap: 10px;
}

.card-icon {
  width: 34px;
  height: 34px;
  border-radius: 9px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.card-title-wrap {
  min-width: 0;
}

.card-title {
  font-size: 13.5px;
  font-weight: 600;
}

.card-desc {
  margin-top: 3px;
  font-size: 12px;
  color: var(--text-secondary);
}

.card-actions {
  display: flex;
  align-items: center;
  gap: 6px;
}

.empty-box {
  grid-column: 1 / -1;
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
  width: 500px;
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
  resize: vertical;
}

.modal-foot {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.seed-library-wrap {
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.seed-filter-bar {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  flex-wrap: wrap;
}

.seed-cats {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  flex: 1;
}

.cat-pill {
  padding: 5px 10px;
  border-radius: 999px;
  font-size: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
}

.cat-pill.active {
  background: var(--accent-soft);
  border-color: var(--accent);
  color: var(--accent);
  font-weight: 600;
}

.seed-search {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 6px 10px;
  border-radius: 9px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  min-width: 220px;
}

.seed-search input {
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

.seed-cat-tag {
  display: inline-block;
  margin-bottom: 8px;
  padding: 2px 7px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  font-size: 11px;
  font-weight: 500;
}

.seg-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
}

.modal-card-wide {
  width: min(680px, 94vw);
  max-height: 88vh;
  overflow-y: auto;
}

.form-row-2 {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.form-row-3 {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 10px;
}

.form-row-2 > div,
.form-row-3 > div {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.form-body select {
  padding: 8px 10px;
  border-radius: 9px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12.5px;
  outline: none;
}

.agent-id-sub {
  font-size: 11.5px;
  font-weight: 400;
  color: var(--text-muted);
}

.agent-meta-line {
  margin-top: 4px;
  font-size: 11.5px;
  color: var(--text-secondary);
  word-break: break-all;
}
</style>
