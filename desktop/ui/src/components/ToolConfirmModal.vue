<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { AlertTriangle, ShieldAlert } from 'lucide-vue-next'
import { useChatStore } from '@/stores/chat'
import { formatConfirmArguments, formatConfirmTarget } from '@/utils/confirmQueue'

const chatStore = useChatStore()

const selectedScope = ref<string>('once')
const selectedRule = ref<string>('')
const denyFeedback = ref<string>('')

const confirmTarget = computed(() => formatConfirmTarget(chatStore.pendingConfirm))
const confirmArguments = computed(() => formatConfirmArguments(chatStore.pendingConfirm))
const queueTotal = computed(() => chatStore.confirmQueue.length)
const riskLevel = computed(() => (chatStore.pendingConfirm?.riskLevel || 'medium').toLowerCase())
const isTainted = computed(() => Boolean(chatStore.pendingConfirm?.taintWarning))
const suggestedRules = computed(() => chatStore.pendingConfirm?.suggestedRules ?? [])
const availableScopes = computed(() => {
  if (isTainted.value) return ['once']
  const scopes = chatStore.pendingConfirm?.allowedScopes
  return scopes && scopes.length > 0 ? scopes : ['once']
})

const scopeLabelMap: Record<string, string> = {
  once: '仅本次',
  session: '本会话内自动放行',
  project_local: '本项目本地规则',
  project_shared: '本项目共享规则',
  user_global: '全局用户规则',
}

watch(
  () => chatStore.pendingConfirm?.requestId,
  () => {
    selectedScope.value = 'once'
    selectedRule.value = suggestedRules.value[0] || ''
    denyFeedback.value = ''
  },
  { immediate: true },
)

async function handleDecision(approved: boolean): Promise<void> {
  const scope = isTainted.value ? 'once' : selectedScope.value
  await chatStore.respondToolConfirm(approved, {
    scope,
    selectedRule: approved && scope !== 'once' && selectedRule.value ? selectedRule.value : undefined,
    denyFeedback: !approved && denyFeedback.value.trim() ? denyFeedback.value.trim() : undefined,
  })
}
</script>

<template>
  <Transition name="modal-pop">
    <div v-if="chatStore.pendingConfirm" class="modal-backdrop">
      <div class="confirm-card liquid-glass">
        <div class="confirm-head">
          <div class="warn-badge" :class="riskLevel">
            <ShieldAlert :size="18" />
          </div>
          <div class="confirm-head-text">
            <h3 class="confirm-title">
              需要确认工具执行权限
              <span class="risk-pill" :class="riskLevel">{{ riskLevel.toUpperCase() }}</span>
              <span v-if="queueTotal > 1" class="queue-badge">1/{{ queueTotal }}</span>
            </h3>
            <div class="confirm-tool">{{ chatStore.pendingConfirm.toolName }}</div>
          </div>
        </div>

        <div v-if="isTainted" class="taint-banner">
          <AlertTriangle :size="15" class="taint-icon" />
          <div>
            <div class="taint-title">数据外泄风险警示（不可持久化）</div>
            <div v-if="chatStore.pendingConfirm.taintDetail" class="taint-detail">
              {{ chatStore.pendingConfirm.taintDetail }}
            </div>
          </div>
        </div>

        <p v-if="chatStore.pendingConfirm.reason" class="confirm-reason">
          {{ chatStore.pendingConfirm.reason }}
        </p>

        <div v-if="confirmTarget" class="confirm-target-block">
          <div class="confirm-label">目标路径 / 命令</div>
          <pre class="confirm-detail selectable-text">{{ confirmTarget }}</pre>
        </div>

        <div v-if="confirmArguments" class="confirm-args-block">
          <div class="confirm-label">调用参数</div>
          <pre class="confirm-detail selectable-text">{{ confirmArguments }}</pre>
        </div>

        <div v-if="!isTainted && availableScopes.length > 1" class="confirm-policy-block">
          <div class="confirm-label">授权作用域</div>
          <div class="scope-pills">
            <button
              v-for="sc in availableScopes"
              :key="sc"
              type="button"
              class="scope-pill"
              :class="{ active: selectedScope === sc }"
              @click="selectedScope = sc"
            >
              {{ scopeLabelMap[sc] || sc }}
            </button>
          </div>
          <div v-if="selectedScope !== 'once' && suggestedRules.length > 0" class="rule-select-row">
            <span class="confirm-label">持久化规则</span>
            <select v-model="selectedRule" class="rule-select">
              <option v-for="r in suggestedRules" :key="r" :value="r">{{ r }}</option>
            </select>
          </div>
        </div>

        <div class="deny-feedback-block">
          <input
            v-model="denyFeedback"
            type="text"
            class="deny-feedback-input"
            placeholder="可选：拒绝时填写原因反馈给智能体"
          />
        </div>

        <div class="confirm-actions">
          <button type="button" class="deny-btn" @click="handleDecision(false)">
            拒绝
          </button>
          <button type="button" class="allow-btn" @click="handleDecision(true)">
            允许执行
          </button>
        </div>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.modal-backdrop {
  position: fixed;
  inset: 0;
  background: rgba(0, 0, 0, 0.34);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 90;
}

.confirm-card {
  width: 480px;
  max-width: calc(100vw - 32px);
  border-radius: 18px;
  padding: 18px 20px;
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.confirm-head {
  display: flex;
  align-items: center;
  gap: 12px;
}

.warn-badge {
  width: 36px;
  height: 36px;
  border-radius: 10px;
  background: var(--danger-soft);
  color: var(--danger);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.warn-badge.low {
  background: var(--accent-soft);
  color: var(--accent);
}

.warn-badge.critical {
  background: rgba(220, 38, 38, 0.22);
  color: #ef4444;
}

.confirm-title {
  margin: 0;
  font-size: 15px;
  font-weight: 600;
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.risk-pill {
  font-size: 10px;
  font-weight: 700;
  padding: 2px 6px;
  border-radius: 999px;
  background: rgba(245, 158, 11, 0.16);
  color: #d97706;
}

.risk-pill.low {
  background: var(--accent-soft);
  color: var(--accent);
}

.risk-pill.high,
.risk-pill.critical {
  background: var(--danger-soft);
  color: var(--danger);
}

.queue-badge {
  font-size: 11px;
  font-weight: 600;
  padding: 2px 7px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.taint-banner {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  padding: 10px 12px;
  border-radius: 10px;
  background: rgba(239, 68, 68, 0.12);
  border: 1px solid rgba(239, 68, 68, 0.35);
  color: var(--danger);
  font-size: 12px;
}

.taint-icon {
  flex-shrink: 0;
  margin-top: 2px;
}

.taint-title {
  font-weight: 600;
}

.taint-detail {
  margin-top: 2px;
  opacity: 0.9;
  word-break: break-word;
}

.confirm-label {
  font-size: 11px;
  font-weight: 600;
  color: var(--text-secondary);
  margin-bottom: 4px;
}

.confirm-tool {
  font-size: 12px;
  font-family: 'Cascadia Code', Consolas, monospace;
  color: var(--accent);
}

.confirm-reason {
  margin: 0;
  font-size: 13px;
  color: var(--text-secondary);
}

.confirm-detail {
  margin: 0;
  padding: 10px;
  border-radius: 10px;
  background: var(--bg-code);
  border: 1px solid var(--border-subtle);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 12px;
  max-height: 150px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
}

.confirm-policy-block {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.scope-pills {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.scope-pill {
  padding: 4px 10px;
  border-radius: 999px;
  font-size: 11.5px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  border: 1px solid transparent;
}

.scope-pill.active {
  background: var(--accent-soft);
  color: var(--accent);
  border-color: var(--accent);
  font-weight: 600;
}

.rule-select-row {
  display: flex;
  flex-direction: column;
}

.rule-select,
.deny-feedback-input {
  width: 100%;
  padding: 7px 10px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-code);
  color: var(--text-primary);
  font-size: 12px;
  font-family: inherit;
}

.confirm-actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 2px;
}

.deny-btn,
.allow-btn {
  padding: 7px 16px;
  border-radius: 9px;
  font-size: 13px;
  font-weight: 500;
}

.deny-btn {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.allow-btn {
  background: var(--accent);
  color: var(--text-on-accent);
}

.allow-btn:hover {
  background: var(--accent-hover);
}
</style>
