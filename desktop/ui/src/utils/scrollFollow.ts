/** Distance (px) from the bottom within which the chat list re-engages auto-follow when scrolling down. */
export const STICK_TO_BOTTOM_THRESHOLD_PX = 80

export interface ScrollMetrics {
  scrollTop: number
  scrollHeight: number
  clientHeight: number
}

export function distanceFromBottom(m: ScrollMetrics): number {
  return Math.max(0, m.scrollHeight - m.scrollTop - m.clientHeight)
}

/**
 * Decides whether auto-follow stays enabled after a scroll event.
 * - Any deliberate upward movement (`scrollTop` decreased by > 0.5px and > 2px from bottom)
 *   pauses following immediately — even within 80px of bottom — so smooth wheel / precision
 *   touchpad scrolls never fight the streaming auto-scroller.
 * - Near the bottom (when scrolling down or stationary) → follow.
 * - Content grew under a programmatic scroll (`scrollTop >= previousScrollTop`) → keep previous state.
 */
export function nextStickToBottom(
  previous: boolean,
  previousScrollTop: number,
  m: ScrollMetrics,
  threshold = STICK_TO_BOTTOM_THRESHOLD_PX,
): boolean {
  const dist = distanceFromBottom(m)
  if (m.scrollTop < previousScrollTop - 0.5 && dist > 2) {
    return false
  }
  if (dist <= threshold) {
    return true
  }
  return previous
}

/**
 * Computes one 60fps smooth-chase interpolation step toward `targetScrollTop`.
 * - Large jumps (> 560px, e.g. switching sessions) or tiny sub-pixel deltas snap immediately.
 * - Intermediate deltas (new streamed line / tool card) glide smoothly with an exponential ease-out
 *   so 22px line-wraps never judder vertically.
 */
export function stepLerpScrollTop(
  currentScrollTop: number,
  targetScrollTop: number,
  factor = 0.3,
): { next: number; settled: boolean } {
  const delta = targetScrollTop - currentScrollTop
  if (delta <= 1.5 || delta > 560) {
    return { next: targetScrollTop, settled: true }
  }
  const step = Math.max(1.5, delta * factor)
  const next = Math.min(targetScrollTop, currentScrollTop + step)
  return {
    next,
    settled: targetScrollTop - next <= 1.5,
  }
}
