<script setup lang="ts">
import { computed } from 'vue'
import { ChevronDown, ChevronRight, FileCode2, FileText, Folder, FolderOpen } from 'lucide-vue-next'
import type { FsEntry } from '@/bridge/types'
import { useWorkspaceStore } from '@/stores/workspace'
import { resolveFsEntryPath } from '@/utils/fsEntries'

const props = defineProps<{
  entry: FsEntry
  depth: number
}>()

const workspaceStore = useWorkspaceStore()

const entryPath = computed(() => resolveFsEntryPath(props.entry))
const isExpanded = computed(() => Boolean(entryPath.value) && workspaceStore.expandedDirs.has(entryPath.value))
const isDirLoading = computed(() => Boolean(entryPath.value) && workspaceStore.loadingDirs.has(entryPath.value))
const hasLoadedChildren = computed(() => Boolean(entryPath.value) && entryPath.value in workspaceStore.treeEntries)
const children = computed(() => (entryPath.value ? (workspaceStore.treeEntries[entryPath.value] ?? []) : []))
const isActiveRow = computed(() => {
  if (!entryPath.value) return false
  if (props.entry.isDirectory) {
    return workspaceStore.selectedTreePath === entryPath.value
  }
  return workspaceStore.activeTabId === entryPath.value || workspaceStore.selectedTreePath === entryPath.value
})

function onClick(): void {
  if (!entryPath.value) return
  if (props.entry.isDirectory) {
    void workspaceStore.toggleDir(props.entry)
  } else {
    void workspaceStore.openFileTab(props.entry)
  }
}

function isCodeFile(name: string): boolean {
  return /\.(ts|tsx|js|jsx|vue|cs|csproj|json|css|scss|py|ps1|sh|yml|yaml|sql|html|xml)$/i.test(name)
}
</script>

<template>
  <div>
    <button
      type="button"
      class="tree-row"
      :class="{ active: isActiveRow }"
      :aria-expanded="entry.isDirectory ? isExpanded : undefined"
      :aria-selected="isActiveRow"
      role="treeitem"
      :style="{ paddingLeft: `${10 + depth * 14}px` }"
      @click="onClick"
    >
      <span v-if="entry.isDirectory" class="chevron">
        <ChevronDown v-if="isExpanded" :size="13" />
        <ChevronRight v-else :size="13" />
      </span>
      <span v-else class="chevron-spacer" />

      <FolderOpen v-if="entry.isDirectory && isExpanded" :size="14" class="folder-icon" />
      <Folder v-else-if="entry.isDirectory" :size="14" class="folder-icon" />
      <FileCode2 v-else-if="isCodeFile(entry.name)" :size="14" class="code-icon" />
      <FileText v-else :size="14" class="file-icon" />

      <span class="entry-name">{{ entry.name }}</span>
    </button>

    <div v-if="entry.isDirectory && isExpanded" role="group">
      <div
        v-if="isDirLoading && children.length === 0"
        class="tree-status-row"
        :style="{ paddingLeft: `${29 + (depth + 1) * 14}px` }"
      >
        正在加载…
      </div>
      <div
        v-else-if="hasLoadedChildren && children.length === 0"
        class="tree-status-row"
        :style="{ paddingLeft: `${29 + (depth + 1) * 14}px` }"
      >
        空目录
      </div>
      <FileTreeNode
        v-for="child in children"
        :key="resolveFsEntryPath(child) || `${entryPath}/${child.name}`"
        :entry="child"
        :depth="depth + 1"
      />
    </div>
  </div>
</template>

<style scoped>
.tree-row {
  width: 100%;
  height: 27px;
  padding-right: 10px;
  display: flex;
  align-items: center;
  gap: 5px;
  border-radius: 6px;
  font-size: 12.5px;
  color: var(--text-secondary);
  text-align: left;
  transition: background 0.12s ease, color 0.12s ease;
}

.tree-row:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.tree-row.active {
  background: var(--bg-surface-active);
  color: var(--text-primary);
  font-weight: 500;
}

.chevron,
.chevron-spacer {
  width: 14px;
  height: 14px;
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
}

.folder-icon {
  flex-shrink: 0;
  color: var(--accent);
}

.code-icon,
.file-icon {
  flex-shrink: 0;
  color: var(--text-muted);
}

.entry-name {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.tree-status-row {
  height: 24px;
  display: flex;
  align-items: center;
  font-size: 11.5px;
  color: var(--text-muted);
  user-select: none;
}
</style>
