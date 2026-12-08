<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { Copy, MessageSquarePlus, Pencil, Plus, Search, Sparkles, Trash2, Users, X } from 'lucide-vue-next'
import ExpertAvatar from './ExpertAvatar.vue'
import { useAppStore } from '@/stores/app'
import { useChatStore } from '@/stores/chat'
import { useExtensionsStore } from '@/stores/extensions'
import type { ExpertPreset, ExpertSeed, SkillItem } from '@/bridge/types'

const appStore = useAppStore()
const chatStore = useChatStore()
const extStore = useExtensionsStore()

const activeTab = ref<'skills' | 'experts' | 'seed-library'>('seed-library')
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

onMounted(() => {
  void extStore.loadSkills()
  void extStore.loadExperts()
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
          <button type="button" class="seg-btn" :class="{ active: activeTab === 'skills' }" @click="activeTab = 'skills'">
            技能 ({{ extStore.skills.length }})
          </button>
        </div>
        <button v-if="activeTab === 'skills'" type="button" class="primary-btn" @click="openNewSkill">
          <Plus :size="15" />
          <span>新建技能</span>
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
</style>
