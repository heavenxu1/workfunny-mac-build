<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { formatElapsed } from '@/utils/toolCardFormat'

const props = defineProps<{
  startedAt?: number
}>()

const nowMs = ref(Date.now())
let timer: ReturnType<typeof setInterval> | null = null

function stop(): void {
  if (timer !== null) {
    clearInterval(timer)
    timer = null
  }
}

watch(
  () => props.startedAt,
  (startedAt) => {
    stop()
    if (typeof startedAt === 'number') {
      nowMs.value = Date.now()
      timer = setInterval(() => {
        nowMs.value = Date.now()
      }, 100)
    }
  },
  { immediate: true },
)

onBeforeUnmount(stop)

const label = computed(() => {
  if (typeof props.startedAt !== 'number') return ''
  const elapsed = Math.max(0, nowMs.value - props.startedAt)
  return elapsed >= 400 ? formatElapsed(elapsed) : ''
})
</script>

<template>
  <span v-if="label" class="typing-elapsed">{{ label }}</span>
</template>

<style scoped>
.typing-elapsed {
  margin-left: 6px;
  font-size: 11px;
  color: var(--text-muted);
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
  flex-shrink: 0;
}
</style>
