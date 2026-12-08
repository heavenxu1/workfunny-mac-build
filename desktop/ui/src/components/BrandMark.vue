<script setup lang="ts">
import { computed, useId } from 'vue'

withDefaults(
  defineProps<{
    size?: number
    variant?: 'tile' | 'glyph'
  }>(),
  {
    size: 16,
    variant: 'tile',
  },
)

const uid = useId()
const gradId = computed(() => `wf-brand-grad-${uid}`)
const maskId = computed(() => `wf-brand-mask-${uid}`)
</script>

<template>
  <svg
    v-if="variant === 'tile'"
    xmlns="http://www.w3.org/2000/svg"
    viewBox="0 0 48 48"
    :width="size"
    :height="size"
    class="wf-brand-mark"
    role="img"
    aria-label="WorkFunny"
  >
    <defs>
      <linearGradient :id="gradId" x1="0" y1="0" x2="1" y2="1">
        <stop offset="0%" stop-color="var(--accent)" />
        <stop offset="100%" stop-color="var(--accent-hover, var(--accent))" />
      </linearGradient>
    </defs>
    <rect width="48" height="48" rx="11" :fill="`url(#${gradId})`" />
    <g fill="var(--text-on-accent, #ffffff)" transform="translate(-0.5 1)">
      <circle cx="15" cy="28" r="7" />
      <circle cx="24" cy="21" r="10" />
      <circle cx="33" cy="27" r="8" />
      <rect x="15" y="27" width="18" height="8" />
    </g>
    <g
      transform="translate(-0.5 1)"
      fill="none"
      stroke="var(--accent)"
      stroke-width="2"
      stroke-linecap="round"
    >
      <circle cx="20.5" cy="25.5" r="0.8" fill="var(--accent)" />
      <circle cx="28.5" cy="25.5" r="0.8" fill="var(--accent)" />
      <path d="M21.5 29.2q3 2.6 6 0" />
    </g>
  </svg>

  <svg
    v-else
    xmlns="http://www.w3.org/2000/svg"
    viewBox="0 0 48 48"
    :width="size"
    :height="size"
    class="wf-brand-mark"
    role="img"
    aria-label="WorkFunny"
  >
    <defs>
      <mask :id="maskId">
        <rect width="48" height="48" fill="white" />
        <g transform="translate(-0.5 1)" fill="none" stroke="black" stroke-width="2.6" stroke-linecap="round">
          <circle cx="20.5" cy="25.5" r="1.1" fill="black" />
          <circle cx="28.5" cy="25.5" r="1.1" fill="black" />
          <path d="M21 29.2q3.5 3 7 0" />
        </g>
      </mask>
    </defs>
    <g fill="currentColor" :mask="`url(#${maskId})`" transform="translate(-0.5 2) scale(1.08)">
      <circle cx="14" cy="26" r="7.5" />
      <circle cx="23" cy="18.5" r="10.5" />
      <circle cx="32.5" cy="25" r="8.2" />
      <rect x="14" y="25" width="18.5" height="8.5" />
    </g>
  </svg>
</template>

<style scoped>
.wf-brand-mark {
  display: inline-block;
  flex-shrink: 0;
  vertical-align: middle;
}
</style>
