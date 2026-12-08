<script setup lang="ts">
import { useAppStore } from '@/stores/app'

const appStore = useAppStore()
</script>

<template>
  <Transition name="spring-pop">
    <div
      v-if="appStore.contextMenu.visible"
      class="context-menu liquid-glass"
      :style="{ left: `${appStore.contextMenu.x}px`, top: `${appStore.contextMenu.y}px` }"
      @click.stop
    >
      <button
        v-for="item in appStore.contextMenu.items"
        :key="item.id"
        type="button"
        class="menu-item"
        :class="{ danger: item.danger }"
        :disabled="item.disabled"
        @click="
          item.action();
          appStore.closeContextMenu()
        "
      >
        {{ item.label }}
      </button>
    </div>
  </Transition>
</template>

<style scoped>
.context-menu {
  position: fixed;
  min-width: 172px;
  padding: 6px;
  border-radius: 12px;
  z-index: 100;
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.menu-item {
  width: 100%;
  padding: 7px 10px;
  border-radius: 8px;
  text-align: left;
  font-size: 12.5px;
  color: var(--text-primary);
  transition: background 0.14s ease;
}

.menu-item:hover:not(:disabled) {
  background: var(--bg-surface-hover);
}

.menu-item.danger {
  color: var(--danger);
}

.menu-item.danger:hover:not(:disabled) {
  background: var(--danger-soft);
}
</style>
