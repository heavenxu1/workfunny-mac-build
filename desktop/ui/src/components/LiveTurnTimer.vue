<script setup lang="ts">
import { computed } from 'vue'
import { useVisibleTickClock } from '@/composables/useVisibleTickClock'
import { formatElapsed } from '@/utils/toolCardFormat'

const props = defineProps<{
  startedAt?: number
}>()

const nowMs = useVisibleTickClock(100)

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
