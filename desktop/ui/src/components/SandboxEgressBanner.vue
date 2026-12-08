<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ShieldAlert } from 'lucide-vue-next'
import { useChatStore } from '@/stores/chat'

const chatStore = useChatStore()
const submitting = ref(false)

const current = computed(() => chatStore.pendingSandboxEgress)

watch(
  () => (current.value ? `${current.value.sessionId}|${current.value.host}|${current.value.port}` : null),
  () => {
    submitting.value = false
  },
  { immediate: true },
)

async function approve(): Promise<void> {
  if (!current.value || submitting.value) return
  submitting.value = true
  try {
    await chatStore.approveSandboxEgressDomain(current.value.host, current.value.sessionId)
  } finally {
    submitting.value = false
  }
}

function dismiss(): void {
  if (!current.value || submitting.value) return
  chatStore.dismissSandboxEgressAlert(current.value.host, current.value.port, current.value.sessionId)
}
</script>

<template>
  <Transition name="spring-pop">
    <div v-if="current" class="egress-banner liquid-glass">
      <div class="eb-head">
        <div class="eb-icon">
          <ShieldAlert :size="16" />
        </div>
        <div class="eb-title-wrap">
          <div class="eb-title">沙箱出站访问已拦截（{{ current.method }}）</div>
          <div class="eb-host">{{ current.host }}:{{ current.port }}</div>
        </div>
      </div>

      <p class="eb-reason">{{ current.reason }}</p>

      <div class="eb-actions">
        <button type="button" class="btn-secondary" :disabled="submitting" @click="dismiss">
          忽略保持拦截
        </button>
        <button type="button" class="btn-primary" :disabled="submitting" @click="approve">
          本会话临时放行此域名
        </button>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.egress-banner {
  position: fixed;
  right: 20px;
  bottom: 24px;
  z-index: 93;
  width: min(440px, calc(100vw - 32px));
  padding: 14px 16px;
  border-radius: var(--radius-lg);
  display: flex;
  flex-direction: column;
  gap: 10px;
  border: 1px solid rgba(245, 158, 11, 0.42);
}

.eb-head {
  display: flex;
  align-items: center;
  gap: 10px;
}

.eb-icon {
  width: 30px;
  height: 30px;
  border-radius: 8px;
  background: rgba(245, 158, 11, 0.14);
  color: #f59e0b;
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.eb-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
}

.eb-host {
  font-size: 11px;
  color: var(--text-muted);
  word-break: break-all;
}

.eb-reason {
  margin: 0;
  font-size: 12.5px;
  color: var(--text-secondary);
  line-height: 1.45;
}

.eb-actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}

.btn-secondary,
.btn-primary {
  padding: 6px 12px;
  border-radius: var(--radius-sm);
  font-size: 12px;
  font-weight: 500;
  cursor: pointer;
  white-space: nowrap;
}

.btn-secondary {
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-secondary);
}

.btn-primary {
  border: none;
  background: var(--accent);
  color: #fff;
}
</style>
