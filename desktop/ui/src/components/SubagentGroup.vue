<script setup lang="ts">
import { reactive } from 'vue'
import { Bot, CheckCircle2, ChevronDown, ChevronRight, Loader2, XCircle } from 'lucide-vue-next'
import type { SubagentRun } from '@/bridge/types'
import { formatToolDuration } from '@/utils/toolCardFormat'

defineProps<{
  subagents: SubagentRun[]
}>()

const expandedMap = reactive<Record<string, boolean>>({})

function toggle(id: string): void {
  expandedMap[id] = !expandedMap[id]
}
</script>

<template>
  <div class="subagent-grid">
    <div v-for="sub in subagents" :key="sub.id" class="sub-card">
      <button type="button" class="sub-header" @click="toggle(sub.id)">
        <ChevronDown v-if="expandedMap[sub.id]" :size="13" class="chevron" />
        <ChevronRight v-else :size="13" class="chevron" />

        <Bot :size="14" class="sub-icon" />
        <span class="sub-role">{{ sub.role }}</span>
        <span v-if="sub.preset" class="sub-meta-pill">{{ sub.preset }}</span>
        <span v-if="sub.modelId" class="sub-meta-pill model">{{ sub.modelId }}</span>

        <span class="sub-badge" :class="sub.status">
          <Loader2 v-if="sub.status === 'running'" :size="11" class="spin" />
          <CheckCircle2 v-else-if="sub.status === 'completed'" :size="11" />
          <XCircle v-else :size="11" />
          <span>{{ sub.status === 'running' ? '并行中' : sub.status === 'completed' ? '已完成' : '异常' }}</span>
        </span>

        <span
          v-if="sub.promptTokens !== undefined || sub.completionTokens !== undefined || sub.estimatedCredits !== undefined || sub.durationMs !== undefined"
          class="sub-time"
          :title="sub.promptTokens !== undefined || sub.completionTokens !== undefined ? `Prompt: ${sub.promptTokens ?? 0}, Completion: ${sub.completionTokens ?? 0}, Cached: ${sub.cachedTokens ?? 0}` : undefined"
        >
          <template v-if="sub.promptTokens !== undefined || sub.completionTokens !== undefined">
            {{ (sub.promptTokens ?? 0) + (sub.completionTokens ?? 0) }} tok
          </template>
          <template v-if="(sub.promptTokens !== undefined || sub.completionTokens !== undefined) && (sub.estimatedCredits !== undefined || sub.durationMs !== undefined)"> · </template>
          <template v-if="sub.estimatedCredits !== undefined">{{ sub.estimatedCredits }} 积分</template>
          <template v-if="sub.estimatedCredits !== undefined && sub.durationMs !== undefined"> · </template>
          <template v-if="sub.durationMs !== undefined">{{ formatToolDuration(sub.durationMs) }}</template>
        </span>
      </button>

      <div class="sub-summary">
        <div class="sub-task">{{ sub.task }}</div>
        <div v-if="sub.latestStep && sub.status === 'running'" class="sub-step">{{ sub.latestStep }}</div>
      </div>

      <div v-if="sub.result" class="accordion-wrap" :class="{ open: Boolean(expandedMap[sub.id]) }">
        <div class="accordion-inner">
          <div class="sub-result selectable-text">
            <pre>{{ sub.result }}</pre>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.subagent-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
  gap: 8px;
  margin: 8px 0;
}

.sub-card {
  border-radius: 10px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  overflow: hidden;
  display: flex;
  flex-direction: column;
  animation: subCardEnter 200ms var(--ease-out-expo, ease-out) both;
}

@keyframes subCardEnter {
  from {
    opacity: 0;
    transform: translateY(4px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.sub-header {
  width: 100%;
  padding: 7px 10px;
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12.5px;
  text-align: left;
}

.sub-header:hover {
  background: var(--bg-surface-hover);
}

.chevron {
  color: var(--text-muted);
  flex-shrink: 0;
}

.sub-icon {
  color: var(--accent);
  flex-shrink: 0;
}

.sub-role {
  font-weight: 600;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.sub-meta-pill {
  padding: 1px 6px;
  border-radius: 999px;
  font-size: 10.5px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  white-space: nowrap;
}

.sub-meta-pill.model {
  font-family: 'Cascadia Code', Consolas, monospace;
}

.sub-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 500;
  flex-shrink: 0;
}

.sub-badge.running,
.sub-badge.completed {
  background: var(--accent-soft);
  color: var(--accent);
}

.sub-badge.running {
  box-shadow: 0 0 0 0 var(--accent-ring);
  animation: subRing 1.6s ease-out infinite;
}

@keyframes subRing {
  0% {
    box-shadow: 0 0 0 0 var(--accent-ring);
  }
  70% {
    box-shadow: 0 0 0 6px transparent;
  }
  100% {
    box-shadow: 0 0 0 0 transparent;
  }
}

.accordion-wrap {
  display: grid;
  grid-template-rows: 0fr;
  visibility: hidden;
  transition:
    grid-template-rows 220ms var(--ease-out-expo),
    visibility 0s linear 220ms;
}

.accordion-wrap.open {
  grid-template-rows: 1fr;
  visibility: visible;
  transition:
    grid-template-rows 220ms var(--ease-out-expo),
    visibility 0s linear 0s;
}

.accordion-inner {
  min-height: 0;
  overflow: hidden;
}

.sub-badge.error {
  background: var(--danger-soft);
  color: var(--danger);
}

.spin {
  animation: spin 1s linear infinite;
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

.sub-time {
  margin-left: auto;
  font-size: 11px;
  color: var(--text-muted);
}

.sub-summary {
  padding: 0 10px 8px;
  display: flex;
  flex-direction: column;
  gap: 3px;
}

.sub-task {
  font-size: 12px;
  color: var(--text-secondary);
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}

.sub-step {
  font-size: 11px;
  color: var(--accent);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.sub-result {
  padding: 8px 10px;
  border-top: 1px solid var(--border-subtle);
  background: var(--bg-code);
}

.sub-result pre {
  margin: 0;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  line-height: 1.45;
  max-height: 180px;
  overflow: auto;
  white-space: pre-wrap;
}
</style>
