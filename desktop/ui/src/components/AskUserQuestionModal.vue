<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { HelpCircle } from 'lucide-vue-next'
import { useChatStore } from '@/stores/chat'

const chatStore = useChatStore()

const selectedByQuestion = ref<Record<string, string[]>>({})
const customByQuestion = ref<Record<string, string>>({})
const noteText = ref('')
const submitting = ref(false)

const queueTotal = computed(() => chatStore.questionQueue.length)
const current = computed(() => chatStore.pendingQuestion)

watch(
  () => current.value?.requestId,
  () => {
    const nextSel: Record<string, string[]> = {}
    const nextCustom: Record<string, string> = {}
    for (const q of current.value?.questions ?? []) {
      nextSel[q.id] = []
      nextCustom[q.id] = ''
    }
    selectedByQuestion.value = nextSel
    customByQuestion.value = nextCustom
    noteText.value = ''
    submitting.value = false
  },
  { immediate: true },
)

function toggleOption(questionId: string, optValue: string, allowMultiple?: boolean): void {
  const existing = selectedByQuestion.value[questionId] ?? []
  if (allowMultiple) {
    if (existing.includes(optValue)) {
      selectedByQuestion.value = {
        ...selectedByQuestion.value,
        [questionId]: existing.filter((v) => v !== optValue),
      }
    } else {
      selectedByQuestion.value = {
        ...selectedByQuestion.value,
        [questionId]: [...existing, optValue],
      }
    }
  } else {
    selectedByQuestion.value = {
      ...selectedByQuestion.value,
      [questionId]: [optValue],
    }
  }
}

async function submit(cancelled: boolean): Promise<void> {
  if (!current.value || submitting.value) return
  submitting.value = true
  try {
    const customInputs: Record<string, string> = {}
    for (const [qid, text] of Object.entries(customByQuestion.value)) {
      if (text.trim()) {
        customInputs[qid] = text.trim()
      }
    }
    await chatStore.submitUserQuestionAnswer({
      requestId: current.value.requestId,
      cancelled,
      answers: cancelled ? {} : selectedByQuestion.value,
      customInputs: cancelled ? {} : customInputs,
      note: noteText.value.trim() || null,
    })
  } finally {
    submitting.value = false
  }
}
</script>

<template>
  <Transition name="modal-pop">
    <div v-if="current" class="modal-backdrop">
      <div class="question-card liquid-glass">
        <div class="q-head">
          <div class="q-badge">
            <HelpCircle :size="18" />
          </div>
          <div class="q-head-text">
            <h3 class="q-title">
              需要你的确认与补充信息
              <span v-if="queueTotal > 1" class="queue-badge">1/{{ queueTotal }}</span>
            </h3>
            <div class="q-sub">回答后智能体将继续执行当前任务</div>
          </div>
        </div>

        <div class="q-list">
          <div v-for="q in current.questions" :key="q.id" class="q-item">
            <div class="q-item-title">
              {{ q.title }}
              <span class="q-mode-tag">{{ q.allowMultiple ? '多选' : '单选' }}</span>
            </div>
            <p v-if="q.description" class="q-item-desc">{{ q.description }}</p>

            <div v-if="q.options && q.options.length > 0" class="q-options">
              <button
                v-for="opt in q.options"
                :key="opt.value || opt.label"
                type="button"
                class="q-opt-btn"
                :class="{
                  selected: (selectedByQuestion[q.id] ?? []).includes(opt.value || opt.label),
                }"
                @click="toggleOption(q.id, opt.value || opt.label, q.allowMultiple)"
              >
                <div class="q-opt-label">{{ opt.label }}</div>
                <div v-if="opt.description" class="q-opt-desc">{{ opt.description }}</div>
              </button>
            </div>

            <input
              v-if="q.allowCustomInput !== false"
              v-model="customByQuestion[q.id]"
              type="text"
              class="q-input"
              placeholder="补充自定义说明（可选）…"
            />
          </div>
        </div>

        <input
          v-model="noteText"
          type="text"
          class="q-input"
          placeholder="附加备注（可选）…"
        />

        <div class="q-actions">
          <button type="button" class="btn-secondary" :disabled="submitting" @click="submit(true)">
            跳过 / 取消
          </button>
          <button type="button" class="btn-primary" :disabled="submitting" @click="submit(false)">
            提交并继续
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
  z-index: 95;
  background: rgba(15, 23, 42, 0.36);
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 20px;
}

.question-card {
  width: 100%;
  max-width: 560px;
  max-height: 86vh;
  overflow-y: auto;
  border-radius: var(--radius-xl);
  padding: 22px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.q-head {
  display: flex;
  align-items: center;
  gap: 12px;
}

.q-badge {
  width: 36px;
  height: 36px;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.q-title {
  margin: 0;
  font-size: 15px;
  font-weight: 600;
  display: flex;
  align-items: center;
  gap: 8px;
}

.q-sub {
  font-size: 12px;
  color: var(--text-muted);
  margin-top: 2px;
}

.queue-badge {
  font-size: 11px;
  font-weight: 600;
  padding: 2px 7px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
}

.q-list {
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.q-item {
  padding: 12px;
  border-radius: var(--radius-md);
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.q-item-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
  display: flex;
  align-items: center;
  gap: 8px;
}

.q-mode-tag {
  font-size: 10px;
  font-weight: 600;
  padding: 1px 6px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-muted);
}

.q-item-desc {
  margin: 0;
  font-size: 12px;
  color: var(--text-secondary);
}

.q-options {
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.q-opt-btn {
  text-align: left;
  padding: 8px 10px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border-subtle);
  background: transparent;
  cursor: pointer;
  transition: all 0.14s ease;
}

.q-opt-btn:hover {
  border-color: var(--accent);
}

.q-opt-btn.selected {
  background: var(--accent-soft);
  border-color: var(--accent);
}

.q-opt-label {
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text-primary);
}

.q-opt-desc {
  font-size: 11.5px;
  color: var(--text-muted);
  margin-top: 2px;
}

.q-input {
  width: 100%;
  padding: 8px 10px;
  border-radius: var(--radius-sm);
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12.5px;
}

.q-actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 4px;
}

.btn-secondary,
.btn-primary {
  padding: 7px 14px;
  border-radius: var(--radius-sm);
  font-size: 12.5px;
  font-weight: 500;
  cursor: pointer;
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
