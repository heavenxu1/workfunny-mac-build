<script setup lang="ts">
import { computed } from 'vue';
import type { UserProfile } from './types';
import { buildUserTag, formatUserSummary } from './userFormatter';

const props = defineProps<{
  user: UserProfile;
}>();

// Type error: passing string (displayName) where number (user.id) is expected
const userTag = computed(() => buildUserTag(props.user.displayName, props.user.role));
const summaryText = computed(() => formatUserSummary(props.user));
</script>

<template>
  <article class="user-card">
    <header>
      <h3>{{ props.user.displayName }}</h3>
      <span class="tag">{{ userTag }}</span>
    </header>
    <p>{{ summaryText }}</p>
  </article>
</template>