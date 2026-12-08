<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { CheckCircle2, ChevronRight, Compass, Loader2 } from 'lucide-vue-next'
import type { ExploreActivityGroupItem } from '@/utils/toolCardFormat'
import { formatElapsed, formatToolDuration } from '@/utils/toolCardFormat'
import ToolCallCard from './ToolCallCard.vue'

const props = defineProps<{
  group: ExploreActivityGroupItem
}>()

// Collapsed by default so 5-15 read/search calls stay calm & scannable (Cursor / Claude / Antigravity pattern);
// user can toggle open at any moment, even mid-stream.
const expanded = ref(false)

const nowMs = ref(Date.now())
let tickTimer: ReturnType<typeof setInterval> | null = null

function stopTicking(): void {
  if (tickTimer !== null) {
    clearInterval(tickTimer)
    tickTimer = null
  }
}

watch(
  () => props.group.isRunning && typeof props.group.earliestStartedAt === 'number',
  (shouldTick) => {
    stopTicking()
    if (shouldTick) {
      nowMs.value = Date.now()
      tickTimer = setInterval(() => {
        nowMs.value = Date.now()
      }, 100)
    }
  },
  { immediate: true },
)

onBeforeUnmount(stopTicking)

const durationText = computed(() => {
  if (props.group.isRunning && typeof props.group.earliestStartedAt === 'number') {
    return formatElapsed(Math.max(0, nowMs.value - props.group.earliestStartedAt))
  }
  return formatToolDuration(props.group.totalDurationMs)
})
</script>

<template>
  <div class="explore-group" :class="{ running: group.isRunning, open: expanded }">
    <button
      type="button"
      class="explore-summary"
      :aria-expanded="expanded"
      @click="expanded = !expanded"
    >
      <ChevronRight :size="13" class="chevron" :class="{ open: expanded }" />

      <Loader2 v-if="group.isRunning" :size="13" class="status-icon running spin" />
      <CheckCircle2 v-else :size="13" class="status-icon done" />

      <Compass v-if="!group.isRunning" :size="12" class="compass-icon" />

      <span class="headline" :class="{ shimmer: group.isRunning }">
        {{ group.headline }}
      </span>

      <span v-if="group.activeDetail" class="active-detail">
        · {{ group.activeDetail }}
      </span>

      <span v-if="durationText" class="group-duration" :class="{ live: group.isRunning }">
        {{ durationText }}
      </span>
    </button>

    <div class="accordion-wrap" :class="{ open: expanded }">
      <div class="accordion-inner">
        <div class="timeline-rail">
          <ToolCallCard
            v-for="tr in group.traces"
            :key="tr.id"
            :trace="tr"
            compact
          />
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.explore-group {
  margin: 5px 0;
  border-radius: 10px;
  border: 1px solid transparent;
  transition: background-color 0.16s ease, border-color 0.16s ease;
}

@media (prefers-reduced-motion: no-preference) {
  .explore-group {
    animation: groupEnter 180ms var(--ease-out-expo, ease-out) both;
  }
}

@keyframes groupEnter {
  from {
    opacity: 0;
    transform: translateY(3px);
  }
  to {
    opacity: 1;
    transform: translateY(0);
  }
}

.explore-group.running,
.explore-group.open {
  background: var(--bg-surface);
  border-color: var(--border-subtle);
}

.explore-summary {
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

.explore-summary:hover {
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

.status-icon.running {
  color: var(--accent);
}

.status-icon.done {
  color: var(--accent);
  opacity: 0.85;
}

.compass-icon {
  flex-shrink: 0;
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

.headline {
  min-width: 0;
  flex: 0 1 auto;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-weight: 500;
  color: var(--text-secondary);
}

.explore-group.running .headline {
  color: var(--text-primary);
  font-weight: 600;
}

@media (prefers-reduced-motion: no-preference) {
  .headline.shimmer {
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
    animation: textSweep 2.2s linear infinite;
  }
}

@keyframes textSweep {
  from {
    background-position: 100% 0;
  }
  to {
    background-position: -100% 0;
  }
}

.active-detail {
  min-width: 0;
  flex: 1 1 auto;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 11.5px;
  color: var(--text-muted);
}

.group-duration {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
}

.group-duration.live {
  color: var(--accent);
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

.timeline-rail {
  margin: 0 8px 6px 16px;
  padding-left: 8px;
  border-left: 1.5px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
}
</style>
