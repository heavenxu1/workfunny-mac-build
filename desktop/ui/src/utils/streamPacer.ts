import { createDefaultFrameScheduler, type FrameScheduler } from './frameBatcher.ts'

export interface AdaptiveStreamPacer {
  /** Queue a streamed text chunk for `key` to be emitted smoothly across animation frames. */
  push(key: string, chunk: string): void
  /**
   * Smoothly finishes draining `key` at accelerated pace when animation frames are active,
   * then invokes `onComplete`. In non-visual/headless environments or when backlog is tiny,
   * flushes and invokes `onComplete` synchronously.
   */
  drainAndRun(key: string, onComplete: () => void): void
  /** Synchronously flushes all queued chunks and runs any pending drain completion callbacks. */
  flushAll(): void
  /** Synchronously flushes queued chunks for a single key and runs its drain callback if any. */
  flushKey(key: string): void
  /** Returns true if any chunks or drain callbacks are still pending. */
  hasPending(): boolean
  /** Returns remaining UTF-16 length queued for `key`. */
  getPendingLength(key: string): number
}

export interface StreamPacerOptions {
  scheduler?: FrameScheduler
  now?: () => number
  /** Return true when smooth multi-frame pacing should be active (defaults to `typeof requestAnimationFrame === 'function'`). */
  canAnimate?: () => boolean
}

/**
 * Splits `input` after at most `maxCodePoints` Unicode code points without ever splitting
 * a UTF-16 surrogate pair (prevents broken emoji glyphs between animation frames).
 */
export function sliceCodePointsPrefix(
  input: string,
  maxCodePoints: number,
): { head: string; rest: string; totalCodePoints: number } {
  if (!input || maxCodePoints <= 0) {
    return { head: '', rest: input, totalCodePoints: countCodePoints(input) }
  }

  let cpCount = 0
  let splitIndex = input.length
  let i = 0
  while (i < input.length) {
    const code = input.charCodeAt(i)
    const charLen =
      code >= 0xd800 &&
      code <= 0xdbff &&
      i + 1 < input.length &&
      input.charCodeAt(i + 1) >= 0xdc00 &&
      input.charCodeAt(i + 1) <= 0xdfff
        ? 2
        : 1

    if (cpCount === maxCodePoints && splitIndex === input.length) {
      splitIndex = i
    }
    cpCount += 1
    i += charLen
  }

  if (cpCount <= maxCodePoints) {
    return { head: input, rest: '', totalCodePoints: cpCount }
  }
  return {
    head: input.slice(0, splitIndex),
    rest: input.slice(splitIndex),
    totalCodePoints: cpCount,
  }
}

function countCodePoints(input: string): number {
  let count = 0
  for (let i = 0; i < input.length; i += 1) {
    const code = input.charCodeAt(i)
    if (code >= 0xd800 && code <= 0xdbff && i + 1 < input.length) {
      const next = input.charCodeAt(i + 1)
      if (next >= 0xdc00 && next <= 0xdfff) {
        i += 1
      }
    }
    count += 1
  }
  return count
}

/**
 * Smooths coarse multi-sentence SSE chunks (e.g. Gemini `streamGenerateContent` emitting
 * 120-350 chars every ~350ms) into fluid 60fps increments while passing fine-grained
 * token streams (<= 12 code points/frame) through without extra delay.
 */
export function createAdaptiveStreamPacer(
  apply: (key: string, chunk: string) => void,
  options: StreamPacerOptions = {},
): AdaptiveStreamPacer {
  const scheduler = options.scheduler ?? createDefaultFrameScheduler()
  const nowFn = options.now ?? (() => Date.now())
  const canAnimate =
    options.canAnimate ??
    (() => options.scheduler !== undefined || typeof globalThis.requestAnimationFrame === 'function')

  const pending = new Map<string, string>()
  const carry = new Map<string, number>()
  const drainCallbacks = new Map<string, Array<() => void>>()
  let cancelScheduled: (() => void) | null = null
  let lastScheduleMs = 0

  function scheduleIfNeeded(): void {
    if (cancelScheduled !== null) return
    if (pending.size === 0 && drainCallbacks.size === 0) return
    lastScheduleMs = nowFn()
    cancelScheduled = scheduler.request(stepFrame)
  }

  function cancelFrameIfIdle(): void {
    if (pending.size === 0 && drainCallbacks.size === 0 && cancelScheduled !== null) {
      const cancel = cancelScheduled
      cancelScheduled = null
      cancel()
    }
  }

  function safeApply(key: string, text: string): void {
    try {
      apply(key, text)
    } catch (err) {
      console.error('[streamPacer] apply error:', err)
    }
  }

  function safeRunCallback(cb: () => void): void {
    try {
      cb()
    } catch (err) {
      console.error('[streamPacer] drain callback error:', err)
    }
  }

  function runDrainCallbacksForKey(key: string): void {
    const callbacks = drainCallbacks.get(key)
    if (!callbacks || callbacks.length === 0) return
    drainCallbacks.delete(key)
    for (const cb of callbacks) {
      safeRunCallback(cb)
    }
  }

  function computeCharsPerSecond(totalCp: number, isDraining: boolean): number {
    if (isDraining) {
      // Smoothly finishes tail after chat.done: 150 cps baseline, scaling up to 380 cps on large backlogs.
      return 150 + Math.min(230, totalCp * 0.55)
    }
    // Natural readable streaming pace: 110 cps baseline, scaling up to 320 cps on large bursts.
    return 110 + Math.min(210, totalCp * 0.45)
  }

  function stepFrame(): void {
    cancelScheduled = null
    if (pending.size === 0 && drainCallbacks.size === 0) return

    const now = nowFn()
    const hasDom = typeof document !== 'undefined'
    const isHiddenDoc = hasDom && document.hidden === true
    const rawElapsedMs = lastScheduleMs > 0 ? Math.max(0, now - lastScheduleMs) : 16.67
    // Only snap-flush when the window is actually hidden (minimized/tray), or in headless non-DOM
    // environments where a long timer gap signals throttled background execution.
    // Visible DOM windows clamp dt instead of snap-dumping the entire answer on a slow render frame.
    const throttledBackground = isHiddenDoc || (!hasDom && lastScheduleMs > 0 && rawElapsedMs >= 65)
    const dtMs = rawElapsedMs > 0 ? Math.min(Math.max(rawElapsedMs, 4), 80) : 16.67

    const entries = Array.from(pending.entries())
    for (const [key, buf] of entries) {
      if (!buf) {
        pending.delete(key)
        carry.delete(key)
        runDrainCallbacksForKey(key)
        continue
      }

      if (throttledBackground || !canAnimate()) {
        pending.delete(key)
        carry.delete(key)
        safeApply(key, buf)
        runDrainCallbacksForKey(key)
        continue
      }

      const isDraining = drainCallbacks.has(key)
      const totalCp = countCodePoints(buf)
      if (totalCp <= 2) {
        pending.delete(key)
        carry.delete(key)
        safeApply(key, buf)
        runDrainCallbacksForKey(key)
        continue
      }

      const cps = computeCharsPerSecond(totalCp, isDraining)
      const budget = (carry.get(key) ?? 0) + (cps * dtMs) / 1000
      const stepCp = Math.floor(budget)
      if (stepCp < 1) {
        carry.set(key, budget)
        continue
      }

      carry.set(key, budget - stepCp)
      const { head, rest } = sliceCodePointsPrefix(buf, stepCp)
      if (rest) {
        pending.set(key, rest)
      } else {
        pending.delete(key)
        carry.delete(key)
      }
      if (head) {
        safeApply(key, head)
      }
      if (!pending.has(key)) {
        runDrainCallbacksForKey(key)
      }
    }

    // Flush any drain callbacks whose keys already had empty buffers
    for (const key of Array.from(drainCallbacks.keys())) {
      if (!pending.has(key)) {
        runDrainCallbacksForKey(key)
      }
    }

    if (pending.size > 0 || drainCallbacks.size > 0) {
      scheduleIfNeeded()
    }
  }

  function push(key: string, chunk: string): void {
    if (!chunk) return
    // If a prior turn for this key is still draining after drainAndRun, finish it synchronously first
    if (drainCallbacks.has(key)) {
      flushKey(key)
    }
    pending.set(key, (pending.get(key) ?? '') + chunk)
    scheduleIfNeeded()
  }

  function flushKey(key: string): void {
    const buf = pending.get(key)
    carry.delete(key)
    if (buf !== undefined) {
      pending.delete(key)
      if (buf) {
        safeApply(key, buf)
      }
    }
    runDrainCallbacksForKey(key)
    cancelFrameIfIdle()
  }

  function drainAndRun(key: string, onComplete: () => void): void {
    const buf = pending.get(key) ?? ''
    if (!buf || !canAnimate() || countCodePoints(buf) <= 2) {
      flushKey(key)
      onComplete()
      return
    }
    const list = drainCallbacks.get(key) ?? []
    list.push(onComplete)
    drainCallbacks.set(key, list)
    scheduleIfNeeded()
  }

  function flushAll(): void {
    if (cancelScheduled !== null) {
      const cancel = cancelScheduled
      cancelScheduled = null
      cancel()
    }
    carry.clear()
    if (pending.size > 0) {
      const snapshot = Array.from(pending.entries())
      pending.clear()
      for (const [key, buf] of snapshot) {
        if (buf) {
          safeApply(key, buf)
        }
      }
    }
    if (drainCallbacks.size > 0) {
      const cbSnapshot = Array.from(drainCallbacks.values())
      drainCallbacks.clear()
      for (const list of cbSnapshot) {
        for (const cb of list) {
          safeRunCallback(cb)
        }
      }
    }
  }

  function hasPending(): boolean {
    return pending.size > 0 || drainCallbacks.size > 0
  }

  function getPendingLength(key: string): number {
    return pending.get(key)?.length ?? 0
  }

  return {
    push,
    drainAndRun,
    flushAll,
    flushKey,
    hasPending,
    getPendingLength,
  }
}
