<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Globe } from 'lucide-vue-next'
import { useChatStore } from '@/stores/chat'

const chatStore = useChatStore()
const noteText = ref('')
const submitting = ref(false)

const current = computed(() => chatStore.pendingBrowserHandoff)

watch(
  () => current.value?.requestId,
  () => {
    noteText.value = ''
    submitting.value = false
  },
  { immediate: true },
)

async function finish(completed: boolean): Promise<void> {
  if (!current.value || submitting.value) return
  submitting.value = true
  try {
    await chatStore.completeBrowserHandoff(current.value.requestId, completed, noteText.value.trim())
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <Transition name="spring-pop">
    <div v-if="current" class="handoff-banner liquid-glass">
      <div class="hb-head">
        <div class="hb-icon">
          <Globe :size="16" />
        </div>
        <div class="hb-title-wrap">
          <div class="hb-title">伴随浏览器请求人工接管（{{ current.reason }}）</div>
          <div v-if="current.currentUrl" class="hb-url">{{ current.currentUrl }}</div>
        </div>
      </div>

      <p class="hb-instructions">{{ current.instructions }}</p>

      <div class="hb-controls">
        <input
          v-model="noteText"
          type="text"
          class="hb-input"
          placeholder="可选备注（如已完成登录/验证）…"
        />
        <button type="button" class="btn-secondary" :disabled="submitting" @click="finish(false)">
          取消
        </button>
        <button type="button" class="btn-primary" :disabled="submitting" @click="finish(true)">
          我已完成操作，继续
        </button>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.handoff-banner {
  position: fixed;
  right: 20px;
  bottom: 24px;
  z-index: 92;
  width: min(440px, calc(100vw - 32px));
  padding: 14px 16px;
  border-radius: var(--radius-lg);
  display: flex;
  flex-direction: column;
  gap: 10px;
  border: 1px solid rgba(59, 130, 246, 0.35);
}

.hb-head {
  display: flex;
  align-items: center;
  gap: 10px;
}

.hb-icon {
  width: 30px;
  height: 30px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.hb-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
}

.hb-url {
  font-size: 11px;
  color: var(--text-muted);
  word-break: break-all;
}

.hb-instructions {
  margin: 0;
  font-size: 12.5px;
  color: var(--text-secondary);
  line-height: 1.45;
}

.hb-controls {
  display: flex;
  align-items: center;
  gap: 8px;
}

.hb-input {
  flex: 1;
  min-width: 0;
  padding: 6px 10px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12px;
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
