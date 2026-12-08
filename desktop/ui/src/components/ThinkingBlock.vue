<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { ChevronRight, Loader2, Sparkles } from 'lucide-vue-next'
import { formatElapsed, formatToolDuration } from '@/utils/toolCardFormat'

const props = defineProps<{
  content: string
  active?: boolean
  startedAt?: number
  durationMs?: number
}>()

// Open while actively streaming thoughts so the user immediately sees live model activity;
// auto-collapses smoothly once thinking finishes unless the user manually toggled it.
const expanded = ref(Boolean(props.active))
const userToggled = ref(false)
const contentScrollRef = ref<HTMLElement | null>(null)
const stickContentBottom = ref(true)

const nowMs = ref(Date.now())
let tickTimer: ReturnType<typeof setInterval> | null = null

function stopTicking(): void {
  if (tickTimer !== null) {
    clearInterval(tickTimer)
    tickTimer = null
  }
}

watch(
  () => Boolean(props.active),
  (isActive, wasActive) => {
    stopTicking()
    if (isActive) {
      if (!userToggled.value) {
        expanded.value = true
      }
      if (typeof props.startedAt === 'number') {
        nowMs.value = Date.now()
        tickTimer = setInterval(() => {
          nowMs.value = Date.now()
        }, 100)
      }
    } else if (wasActive && !userToggled.value) {
      expanded.value = false
    }
  },
  { immediate: true },
)

watch(
  () => props.content,
  () => {
    if (!props.active || !expanded.value || !stickContentBottom.value) return
    void nextTick(() => {
      const el = contentScrollRef.value
      if (el) {
        el.scrollTop = el.scrollHeight
      }
    })
  },
)

onBeforeUnmount(stopTicking)

function handleToggle(): void {
  userToggled.value = true
  expanded.value = !expanded.value
}

function handleContentScroll(): void {
  const el = contentScrollRef.value
  if (!el) return
  const dist = el.scrollHeight - el.scrollTop - el.clientHeight
  stickContentBottom.value = dist <= 28
}

const durationLabel = computed(() => {
  if (props.active && typeof props.startedAt === 'number') {
    return formatElapsed(Math.max(0, nowMs.value - props.startedAt))
  }
  if (typeof props.durationMs === 'number' && props.durationMs > 0) {
    return formatToolDuration(props.durationMs)
  }
  return ''
})

const headlineText = computed(() => (props.active ? '正在深度思考…' : '已深度思考'))
</script>

<template>
  <div class="thinking-block" :class="{ active: Boolean(active), open: expanded }">
    <button
      type="button"
      class="thinking-summary"
      :aria-expanded="expanded"
      @click="handleToggle"
    >
      <ChevronRight :size="13" class="chevron" :class="{ open: expanded }" />
      <Loader2 v-if="active" :size="13" class="status-icon active spin" />
      <Sparkles v-else :size="12" class="status-icon done" />

      <span class="thinking-title" :class="{ shimmer: Boolean(active) }">
        {{ headlineText }}
      </span>

      <span v-if="durationLabel" class="thinking-duration" :class="{ live: Boolean(active) }">
        {{ durationLabel }}
      </span>
    </button>

    <div class="accordion-wrap" :class="{ open: expanded }">
      <div class="accordion-inner">
        <div
          ref="contentScrollRef"
          class="thinking-body selectable-text"
          @scroll.passive="handleContentScroll"
        >{{ content }}<span v-if="active" class="thinking-cursor" /></div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.thinking-block {
  margin: 4px 0 6px;
  border-radius: 10px;
  border: 1px solid transparent;
  transition: background-color 0.16s ease, border-color 0.16s ease;
}

@media (prefers-reduced-motion: no-preference) {
  .thinking-block {
    animation: thinkingEnter 180ms var(--ease-out-expo, ease-out) both;
  }
}

@keyframes thinkingEnter {
  from {
    opacity: 0;
    transform: translateY(3px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.thinking-block.active,
.thinking-block.open {
  background: var(--bg-surface);
  border-color: var(--border-subtle);
}

.thinking-summary {
  width: 100%;
  padding: 6px 10px;
  border-radius: 9px;
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12.5px;
  color: var(--text-secondary);
  text-align: left;
  transition: background 0.14s ease, color 0.14s ease;
}

.thinking-summary:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.chevron {
  flex-shrink: 0;
  color: var(--text-muted);
  transition: transform 180ms var(--ease-out-expo, ease-out);
}

.chevron.open {
  transform: rotate(90deg);
}

.status-icon {
  flex-shrink: 0;
}

.status-icon.active {
  color: var(--accent);
}

.status-icon.done {
  color: var(--text-muted);
}

.spin {
  animation: spin 1s linear infinite;
}

@media (prefers-reduced-motion: reduce) {
  .spin {
    animation-duration: 5s;
  }
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

.thinking-title {
  font-weight: 500;
  color: var(--text-secondary);
}

.thinking-block.active .thinking-title {
  color: var(--text-primary);
  font-weight: 600;
}

@media (prefers-reduced-motion: no-preference) {
  .thinking-title.shimmer {
    background: linear-gradient(
      90deg,
      var(--text-primary) 0%,
      var(--accent) 50%,
      var(--text-primary) 100%
    );
    background-size: 200% 100%;
    -webkit-background-clip: text;
    background-clip: text;
    -webkit-text-fill-color: transparent;
    animation: thinkingSweep 2.2s linear infinite;
  }
}

@keyframes thinkingSweep {
  from {
    background-position: 100% 0;
  }
  to {
    background-position: -100% 0;
  }
}

.thinking-duration {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
}

.thinking-duration.live {
  color: var(--accent);
}

.accordion-wrap {
  display: grid;
  grid-template-rows: 0fr;
  visibility: hidden;
  transition:
    grid-template-rows 190ms var(--ease-out-expo, ease-out),
    visibility 0s linear 190ms;
}

.accordion-wrap.open {
  grid-template-rows: 1fr;
  visibility: visible;
  transition:
    grid-template-rows 190ms var(--ease-out-expo, ease-out),
    visibility 0s linear 0s;
}

.accordion-inner {
  overflow: hidden;
  min-height: 0;
}

.thinking-body {
  margin: 0 10px 9px 22px;
  padding-left: 10px;
  border-left: 2px solid var(--border-subtle);
  max-height: 190px;
  overflow-y: auto;
  font-size: 12.5px;
  line-height: 1.62;
  color: var(--text-muted);
  white-space: pre-wrap;
  word-break: break-word;
}

.thinking-cursor {
  display: inline-block;
  width: 5px;
  height: 12px;
  margin-left: 2px;
  vertical-align: text-bottom;
  border-radius: 1px;
  background: var(--text-muted);
  opacity: 0.7;
  animation: blink 1s ease-in-out infinite;
}

@media (prefers-reduced-motion: reduce) {
  .thinking-cursor {
    animation: none;
  }
}

@keyframes blink {
  0%,
  100% {
    opacity: 0.75;
  }
  50% {
    opacity: 0.15;
  }
}
</style>
