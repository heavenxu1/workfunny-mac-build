import { onBeforeUnmount, onMounted, reactive, readonly } from 'vue'

export interface ContextKeyState {
  editorFocused: boolean
  terminalFocused: boolean
  modalOpen: boolean
  inputFocused: boolean
}

export type ContextKeyName = keyof ContextKeyState

export interface HotkeyBinding {
  id: string
  /** Key combo string such as 'ctrl+k', 'ctrl+shift+r', 'f5', 'escape', 'mod+s' */
  combo: string
  /** Optional context predicate. */
  when?: (ctx: Readonly<ContextKeyState>, event: KeyboardEvent) => boolean
  /**
   * When true (default), yields to Monaco when `editorFocused` is true or target is inside `.monaco-editor`.
   * Note: built-in editor editing shortcuts (`Ctrl+K`, `Ctrl+F`, `Escape`, `Ctrl+Z`, `Ctrl+Shift+Z`, arrows, `Tab`)
   * always yield when `allowInEditor` is not explicitly `true`.
   */
  yieldToEditor?: boolean
  /** When true (default), yields to terminal when `terminalFocused` is true or target is inside `.xterm`. */
  yieldToTerminal?: boolean
  /** Set `true` only for global host-level overrides like blocking browser reload (`F5`, `Ctrl+R`). */
  allowInEditor?: boolean
  /** Set `true` if shortcut should also run inside terminal. */
  allowInTerminal?: boolean
  /** Defaults to `true` when matched handler executes. */
  preventDefault?: boolean
  stopPropagation?: boolean
  handler: (event: KeyboardEvent, ctx: Readonly<ContextKeyState>) => void | boolean
}

export interface KeyEventLike {
  key: string
  ctrlKey?: boolean
  metaKey?: boolean
  altKey?: boolean
  shiftKey?: boolean
  defaultPrevented?: boolean
  target?: EventTarget | null
  preventDefault?: () => void
  stopPropagation?: () => void
}

const KEY_ALIASES: Record<string, string> = {
  ' ': 'space',
  spacebar: 'space',
  esc: 'escape',
  up: 'arrowup',
  down: 'arrowdown',
  left: 'arrowleft',
  right: 'arrowright',
  del: 'delete',
}

const EDITOR_EDITING_SHORTCUTS = new Set<string>([
  'ctrl+k',
  'meta+k',
  'ctrl+f',
  'meta+f',
  'ctrl+h',
  'meta+h',
  'ctrl+g',
  'meta+g',
  'ctrl+z',
  'meta+z',
  'ctrl+shift+z',
  'meta+shift+z',
  'ctrl+y',
  'meta+y',
  'ctrl+a',
  'meta+a',
  'ctrl+c',
  'meta+c',
  'ctrl+x',
  'meta+x',
  'ctrl+v',
  'meta+v',
  'ctrl+d',
  'meta+d',
  'ctrl+/',
  'meta+/',
  'escape',
  'tab',
  'shift+tab',
  'arrowup',
  'arrowdown',
  'arrowleft',
  'arrowright',
  'home',
  'end',
  'pageup',
  'pagedown',
  'enter',
  'backspace',
  'delete',
])

function normalizeKeyName(rawKey: string): string {
  const lower = rawKey.trim().toLowerCase()
  return KEY_ALIASES[lower] ?? lower
}

export function normalizeEventCombo(
  event: Pick<KeyEventLike, 'key' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>,
): string {
  const parts: string[] = []
  if (event.ctrlKey) parts.push('ctrl')
  if (event.metaKey) parts.push('meta')
  if (event.altKey) parts.push('alt')
  if (event.shiftKey) parts.push('shift')
  const key = normalizeKeyName(event.key || '')
  if (key && key !== 'control' && key !== 'meta' && key !== 'alt' && key !== 'shift') {
    parts.push(key)
  }
  return parts.join('+')
}

export function normalizeComboPattern(pattern: string): string {
  const tokens = pattern
    .split('+')
    .map((part) => part.trim().toLowerCase())
    .filter(Boolean)

  let hasCtrl = false
  let hasMeta = false
  let hasMod = false
  let hasAlt = false
  let hasShift = false
  let mainKey = ''

  for (const token of tokens) {
    if (token === 'ctrl' || token === 'control') {
      hasCtrl = true
    } else if (token === 'meta' || token === 'cmd' || token === 'command') {
      hasMeta = true
    } else if (token === 'mod' || token === 'ctrlcmd') {
      hasMod = true
    } else if (token === 'alt' || token === 'option') {
      hasAlt = true
    } else if (token === 'shift') {
      hasShift = true
    } else {
      mainKey = normalizeKeyName(token)
    }
  }

  const ordered: string[] = []
  if (hasMod) ordered.push('mod')
  if (hasCtrl) ordered.push('ctrl')
  if (hasMeta) ordered.push('meta')
  if (hasAlt) ordered.push('alt')
  if (hasShift) ordered.push('shift')
  if (mainKey) ordered.push(mainKey)
  return ordered.join('+')
}

export function matchesKeyCombo(event: KeyEventLike, pattern: string): boolean {
  const normalizedPattern = normalizeComboPattern(pattern)
  if (!normalizedPattern) return false

  if (normalizedPattern.startsWith('mod+')) {
    const rest = normalizedPattern.slice(4)
    const eventCombo = normalizeEventCombo(event)
    return eventCombo === `ctrl+${rest}` || eventCombo === `meta+${rest}`
  }

  return normalizeEventCombo(event) === normalizedPattern
}

export function isEditorEditingShortcut(combo: string): boolean {
  const normalized = normalizeComboPattern(combo)
  if (EDITOR_EDITING_SHORTCUTS.has(normalized)) return true
  if (normalized.startsWith('mod+')) {
    const rest = normalized.slice(4)
    return EDITOR_EDITING_SHORTCUTS.has(`ctrl+${rest}`)
  }
  return false
}

function closestClass(target: EventTarget | null | undefined, className: string): boolean {
  if (!target || typeof target !== 'object') return false
  const elem = target as {
    closest?: (selector: string) => unknown
    classList?: { contains?: (cls: string) => boolean }
    className?: unknown
    parentElement?: unknown
    parentNode?: unknown
  }

  if (typeof elem.closest === 'function') {
    try {
      return Boolean(elem.closest(`.${className}`))
    } catch {
      // Fallback to parent walk below
    }
  }

  let current: unknown = elem
  let depth = 0
  while (current && typeof current === 'object' && depth < 64) {
    const node = current as {
      classList?: { contains?: (cls: string) => boolean }
      className?: unknown
      parentElement?: unknown
      parentNode?: unknown
    }
    if (node.classList?.contains?.(className)) {
      return true
    }
    if (typeof node.className === 'string' && node.className.split(/\s+/).includes(className)) {
      return true
    }
    current = node.parentElement ?? node.parentNode ?? null
    depth += 1
  }
  return false
}

export function isTargetInsideMonaco(target: EventTarget | null | undefined): boolean {
  return closestClass(target, 'monaco-editor')
}

export function isTargetInsideTerminal(target: EventTarget | null | undefined): boolean {
  return closestClass(target, 'xterm')
}

export function isEditableInputTarget(target: EventTarget | null | undefined): boolean {
  if (!target || typeof target !== 'object') return false
  if (isTargetInsideMonaco(target)) return false
  const elem = target as {
    tagName?: string
    isContentEditable?: boolean
  }
  const tag = typeof elem.tagName === 'string' ? elem.tagName.toUpperCase() : ''
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
    return true
  }
  return elem.isContentEditable === true
}

export function createBrowserReloadBlockBindings(): HotkeyBinding[] {
  return [
    {
      id: 'workbench.blockReload.f5',
      combo: 'f5',
      allowInEditor: true,
      allowInTerminal: true,
      preventDefault: true,
      handler: () => true,
    },
    {
      id: 'workbench.blockReload.ctrlR',
      combo: 'mod+r',
      allowInEditor: true,
      allowInTerminal: true,
      preventDefault: true,
      handler: () => true,
    },
    {
      id: 'workbench.blockReload.ctrlShiftR',
      combo: 'mod+shift+r',
      allowInEditor: true,
      allowInTerminal: true,
      preventDefault: true,
      handler: () => true,
    },
  ]
}

export interface ContextKeyHotkeyManagerOptions {
  initialState?: Partial<ContextKeyState>
  includeReloadGuard?: boolean
}

export interface ContextKeyHotkeyManager {
  readonly state: Readonly<ContextKeyState>
  setContextKey: (key: ContextKeyName, value: boolean) => void
  updateContextKeys: (patch: Partial<ContextKeyState>) => void
  registerBinding: (binding: HotkeyBinding) => () => void
  handleKeyDown: (event: KeyEventLike) => boolean
  attach: (target?: EventTarget) => () => void
  detach: () => void
}

export function createContextKeyHotkeyManager(
  options: ContextKeyHotkeyManagerOptions = {},
): ContextKeyHotkeyManager {
  const state = reactive<ContextKeyState>({
    editorFocused: options.initialState?.editorFocused ?? false,
    terminalFocused: options.initialState?.terminalFocused ?? false,
    modalOpen: options.initialState?.modalOpen ?? false,
    inputFocused: options.initialState?.inputFocused ?? false,
  })

  const bindings: HotkeyBinding[] = []
  let attachedTarget: EventTarget | null = null
  let listener: ((event: Event) => void) | null = null

  const registerBinding = (binding: HotkeyBinding): (() => void) => {
    const existingIdx = bindings.findIndex((b) => b.id === binding.id)
    if (existingIdx >= 0) {
      bindings.splice(existingIdx, 1)
    }
    bindings.push(binding)
    return () => {
      const idx = bindings.findIndex((b) => b.id === binding.id)
      if (idx >= 0) {
        bindings.splice(idx, 1)
      }
    }
  }

  if (options.includeReloadGuard !== false) {
    for (const reloadBinding of createBrowserReloadBlockBindings()) {
      registerBinding(reloadBinding)
    }
  }

  const handleKeyDown = (event: KeyEventLike): boolean => {
    if (event.defaultPrevented) {
      return false
    }

    const eventCombo = normalizeEventCombo(event)
    if (!eventCombo) {
      return false
    }

    const inMonaco = state.editorFocused || isTargetInsideMonaco(event.target)
    const inTerminal = state.terminalFocused || isTargetInsideTerminal(event.target)
    const inInput = !inMonaco && (state.inputFocused || isEditableInputTarget(event.target))

    const effectiveContext: Readonly<ContextKeyState> = {
      editorFocused: inMonaco,
      terminalFocused: inTerminal,
      modalOpen: state.modalOpen,
      inputFocused: inInput,
    }

    // Iterate newest-first so scoped registrations take precedence cleanly.
    for (let i = bindings.length - 1; i >= 0; i -= 1) {
      const binding = bindings[i]
      if (!matchesKeyCombo(event, binding.combo)) {
        continue
      }

      const editorConflict = isEditorEditingShortcut(eventCombo)
      if (inMonaco && !binding.allowInEditor) {
        if (editorConflict || binding.yieldToEditor !== false) {
          continue
        }
      }

      if (inTerminal && !binding.allowInTerminal && binding.yieldToTerminal !== false) {
        continue
      }

      if (binding.when && !binding.when(effectiveContext, event as KeyboardEvent)) {
        continue
      }

      const handled = binding.handler(event as KeyboardEvent, effectiveContext)
      if (handled === false) {
        continue
      }

      if (binding.preventDefault !== false) {
        event.preventDefault?.()
      }
      if (binding.stopPropagation) {
        event.stopPropagation?.()
      }
      return true
    }

    return false
  }

  const detach = (): void => {
    if (attachedTarget && listener) {
      // Must match capture=false bubbling registration
      attachedTarget.removeEventListener('keydown', listener, false)
    }
    attachedTarget = null
    listener = null
  }

  const attach = (target: EventTarget = window): (() => void) => {
    detach()
    attachedTarget = target
    listener = (event: Event) => {
      handleKeyDown(event as KeyboardEvent)
    }
    // Hard invariant (§7.4 / A.5 #21): ALWAYS bubbling phase (capture = false), NEVER capture phase
    target.addEventListener('keydown', listener, false)
    return detach
  }

  return {
    state: readonly(state),
    setContextKey(key, value) {
      state[key] = value
    },
    updateContextKeys(patch) {
      if (patch.editorFocused !== undefined) state.editorFocused = patch.editorFocused
      if (patch.terminalFocused !== undefined) state.terminalFocused = patch.terminalFocused
      if (patch.modalOpen !== undefined) state.modalOpen = patch.modalOpen
      if (patch.inputFocused !== undefined) state.inputFocused = patch.inputFocused
    },
    registerBinding,
    handleKeyDown,
    attach,
    detach,
  }
}

export interface UseContextKeyHotkeysOptions extends ContextKeyHotkeyManagerOptions {
  target?: EventTarget
  autoAttach?: boolean
}

export function useContextKeyHotkeys(
  options: UseContextKeyHotkeysOptions = {},
): ContextKeyHotkeyManager {
  const manager = createContextKeyHotkeyManager(options)

  if (options.autoAttach !== false) {
    onMounted(() => {
      const target = options.target ?? (typeof window !== 'undefined' ? window : undefined)
      if (target) {
        manager.attach(target)
      }
    })
  }

  onBeforeUnmount(() => {
    manager.detach()
  })

  return manager
}
