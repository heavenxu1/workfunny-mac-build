/**
 * Coalesces high-frequency text chunks (e.g. `chat.delta`, `tool.progress`) into at most
 * one apply per animation frame per key, so the chat list re-renders once per frame
 * instead of once per token.
 *
 * - Chunks for the same key are concatenated in arrival order.
 * - Keys are flushed in first-arrival order to preserve cross-key ordering.
 * - A timeout fallback guarantees progress when `requestAnimationFrame` is throttled
 *   (hidden / minimized-to-tray WebView2 windows pause rAF).
 * - `flushAll()` must be called synchronously before any other event that reads or
 *   mutates the same state, so ordering relative to non-batched events is unchanged.
 */

export interface FrameScheduler {
  request(cb: () => void): () => void
}

export interface FrameBatcher {
  push(key: string, chunk: string): void
  flushAll(): void
  hasPending(): boolean
  dispose(): void
}

export const FRAME_BATCH_FALLBACK_MS = 100

export function createDefaultFrameScheduler(fallbackMs = FRAME_BATCH_FALLBACK_MS): FrameScheduler {
  return {
    request(cb: () => void): () => void {
      let done = false
      let rafId: number | null = null
      let timerId: ReturnType<typeof setTimeout> | null = null
      const run = (): void => {
        if (done) return
        done = true
        if (rafId !== null && typeof cancelAnimationFrame === 'function') cancelAnimationFrame(rafId)
        if (timerId !== null) clearTimeout(timerId)
        cb()
      }
      if (typeof requestAnimationFrame === 'function') {
        rafId = requestAnimationFrame(run)
      }
      timerId = setTimeout(run, typeof requestAnimationFrame === 'function' ? fallbackMs : 16)
      return () => {
        done = true
        if (rafId !== null && typeof cancelAnimationFrame === 'function') cancelAnimationFrame(rafId)
        if (timerId !== null) clearTimeout(timerId)
      }
    },
  }
}

export function createFrameBatcher(
  apply: (key: string, text: string) => void,
  scheduler: FrameScheduler = createDefaultFrameScheduler(),
): FrameBatcher {
  const pending = new Map<string, string[]>()
  let cancelScheduled: (() => void) | null = null

  function flushAll(): void {
    if (cancelScheduled) {
      cancelScheduled()
      cancelScheduled = null
    }
    if (pending.size === 0) return
    const entries = Array.from(pending.entries())
    pending.clear()
    for (const [key, parts] of entries) {
      const text = parts.join('')
      if (!text) continue
      try {
        apply(key, text)
      } catch (err) {
        // Never rethrow: flushAll runs before terminal events (e.g. chat.done) and must not block them;
        // remaining keys are still applied so one bad chunk never drops other sessions' text.
        console.error('[frameBatcher] apply failed', err)
      }
    }
  }

  function push(key: string, chunk: string): void {
    if (!chunk) return
    const parts = pending.get(key)
    if (parts) {
      parts.push(chunk)
    } else {
      pending.set(key, [chunk])
    }
    if (!cancelScheduled) {
      cancelScheduled = scheduler.request(() => {
        cancelScheduled = null
        flushAll()
      })
    }
  }

  return {
    push,
    flushAll,
    hasPending: () => pending.size > 0,
    dispose(): void {
      if (cancelScheduled) cancelScheduled()
      cancelScheduled = null
      pending.clear()
    },
  }
}
