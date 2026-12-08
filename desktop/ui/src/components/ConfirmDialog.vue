<script setup lang="ts">
import { nextTick, ref, watch } from 'vue'
import { AlertTriangle, HelpCircle } from 'lucide-vue-next'
import { useAppStore } from '@/stores/app'

const appStore = useAppStore()
const dialogRef = ref<HTMLDialogElement | null>(null)
const cancelBtnRef = ref<HTMLButtonElement | null>(null)
let pressedOutside = false

watch(
  () => appStore.confirmDialog.open,
  (isOpen) => {
    const el = dialogRef.value
    if (!el) return
    if (isOpen) {
      if (!el.open) {
        el.returnValue = ''
        el.showModal()
      }
      // Put initial focus on the safe Cancel action to prevent accidental Enter/Space destructive confirmation
      void nextTick(() => {
        cancelBtnRef.value?.focus()
      })
    } else if (el.open) {
      el.close('')
    }
  },
)

function isPointerOutsideDialog(e: PointerEvent, dialog: HTMLDialogElement): boolean {
  const rect = dialog.getBoundingClientRect()
  return (
    e.clientX < rect.left ||
    e.clientX > rect.right ||
    e.clientY < rect.top ||
    e.clientY > rect.bottom
  )
}

function onDialogPointerDown(e: PointerEvent): void {
  const el = dialogRef.value
  pressedOutside = el ? isPointerOutsideDialog(e, el) : false
}

function onDialogPointerUp(e: PointerEvent): void {
  const el = dialogRef.value
  if (el && pressedOutside && isPointerOutsideDialog(e, el)) {
    el.close('cancel')
  }
  pressedOutside = false
}

function onNativeClose(): void {
  const el = dialogRef.value
  const val = el?.returnValue ?? ''
  if (el) {
    el.returnValue = ''
  }
  appStore.resolveConfirm(val === 'confirm')
}
</script>

<template>
  <dialog
    ref="dialogRef"
    class="native-confirm-dialog liquid-glass"
    aria-labelledby="wf-confirm-dialog-title"
    aria-describedby="wf-confirm-dialog-desc"
    @pointerdown="onDialogPointerDown"
    @pointerup="onDialogPointerUp"
    @close="onNativeClose"
  >
    <div class="confirm-header">
      <div class="confirm-icon" :class="{ danger: appStore.confirmDialog.danger !== false }">
        <AlertTriangle v-if="appStore.confirmDialog.danger !== false" :size="18" />
        <HelpCircle v-else :size="18" />
      </div>
      <div class="confirm-copy">
        <h1 id="wf-confirm-dialog-title" class="confirm-title">
          {{ appStore.confirmDialog.title }}
        </h1>
        <p id="wf-confirm-dialog-desc" class="confirm-desc">
          {{ appStore.confirmDialog.message }}
        </p>
      </div>
    </div>

    <form method="dialog" class="confirm-actions">
      <button
        ref="cancelBtnRef"
        value="cancel"
        autofocus
        class="confirm-btn cancel"
      >
        {{ appStore.confirmDialog.cancelText || '取消' }}
      </button>
      <button
        value="confirm"
        class="confirm-btn primary"
        :class="{ danger: appStore.confirmDialog.danger !== false }"
      >
        {{ appStore.confirmDialog.confirmText || '确认删除' }}
      </button>
    </form>
  </dialog>
</template>

<style scoped>
.native-confirm-dialog {
  width: 400px;
  max-width: calc(100vw - 32px);
  padding: 20px 22px 18px;
  border-radius: 18px;
  color: var(--text-primary);
  margin: auto;
}

.native-confirm-dialog:modal {
  overscroll-behavior: contain;
}

.native-confirm-dialog::backdrop {
  background: rgba(8, 12, 18, 0.34);
  backdrop-filter: blur(3px);
  overflow: hidden;
  overscroll-behavior: contain;
}

@media (prefers-reduced-motion: no-preference) {
  .native-confirm-dialog[open] {
    animation: confirmPop 200ms var(--ease-out-expo, ease-out) both;
  }
}

@keyframes confirmPop {
  from {
    opacity: 0;
    transform: translateY(8px) scale(0.97);
  }
  to {
    opacity: 1;
    transform: translateY(0) scale(1);
  }
}

.confirm-header {
  display: flex;
  align-items: flex-start;
  gap: 13px;
}

.confirm-icon {
  width: 36px;
  height: 36px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  background: var(--accent-soft);
  color: var(--accent);
}

.confirm-icon.danger {
  background: var(--danger-soft);
  color: var(--danger);
}

.confirm-copy {
  flex: 1;
  min-width: 0;
}

.confirm-title {
  margin: 0;
  font-size: 15.5px;
  font-weight: 600;
  line-height: 1.35;
  color: var(--text-primary);
}

.confirm-desc {
  margin: 6px 0 0;
  font-size: 13px;
  line-height: 1.55;
  color: var(--text-secondary);
  word-break: break-word;
}

.confirm-actions {
  margin-top: 18px;
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 8px;
}

.confirm-btn {
  height: 34px;
  padding: 0 15px;
  border-radius: 9px;
  font-size: 13px;
  font-weight: 500;
  transition: background 0.14s ease, color 0.14s ease, border-color 0.14s ease;
}

.confirm-btn.cancel {
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-secondary);
}

.confirm-btn.cancel:hover {
  background: var(--bg-surface-hover);
  border-color: var(--border-strong);
  color: var(--text-primary);
}

.confirm-btn.primary {
  background: var(--accent);
  color: var(--text-on-accent);
  font-weight: 600;
}

.confirm-btn.primary:hover {
  background: var(--accent-hover);
}

.confirm-btn.primary.danger {
  background: var(--danger);
  color: #ffffff;
}

.confirm-btn.primary.danger:hover {
  filter: brightness(1.06);
}
</style>
