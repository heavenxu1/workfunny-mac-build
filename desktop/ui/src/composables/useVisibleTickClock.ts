import { onScopeDispose, ref, type Ref } from 'vue'

export interface VisibleTickClockPorts {
  now: () => number
  setInterval: (callback: () => void, intervalMs: number) => unknown
  clearInterval: (handle: unknown) => void
  isHidden: () => boolean
  addHiddenClass: () => void
  removeHiddenClass: () => void
  subscribeVisibility: (listener: () => void) => () => void
}

const HIDDEN_CLASS = 'is-window-hidden'

export class VisibleTickClock {
  #ports: VisibleTickClockPorts
  #intervalMs: number
  #refCount = 0
  #timer: unknown = null
  #unsubVisibility: (() => void) | null = null
  #currentNow: number
  #listeners = new Set<(now: number) => void>()

  constructor(ports: VisibleTickClockPorts, intervalMs = 100) {
    this.#ports = ports
    this.#intervalMs = intervalMs
    this.#currentNow = ports.now()
  }

  getNow(): number {
    return this.#currentNow
  }

  subscribe(listener: (now: number) => void): () => void {
    this.#listeners.add(listener)
    this.#refCount += 1
    if (this.#refCount === 1) {
      this.#attach()
    }

    let released = false
    const release = () => {
      if (released) return
      released = true
      this.#listeners.delete(listener)
      this.#refCount -= 1
      if (this.#refCount <= 0) {
        this.#refCount = 0
        this.#detach()
      }
    }

    listener(this.#currentNow)
    return release
  }

  #attach(): void {
    this.#unsubVisibility = this.#ports.subscribeVisibility(() => {
      this.#handleVisibility()
    })
    if (this.#ports.isHidden()) {
      this.#ports.addHiddenClass()
      this.#stopTicking()
      return
    }
    this.#ports.removeHiddenClass()
    this.#currentNow = this.#ports.now()
    this.#startTicking()
  }

  #detach(): void {
    this.#stopTicking()
    if (this.#unsubVisibility) {
      this.#unsubVisibility()
      this.#unsubVisibility = null
    }
    this.#ports.removeHiddenClass()
    this.#listeners.clear()
  }

  #handleVisibility(): void {
    if (this.#refCount <= 0) return
    if (this.#ports.isHidden()) {
      this.#stopTicking()
      this.#ports.addHiddenClass()
      return
    }
    this.#ports.removeHiddenClass()
    this.#publish(this.#ports.now())
    this.#startTicking()
  }

  #startTicking(): void {
    if (this.#timer != null || this.#ports.isHidden()) return
    this.#timer = this.#ports.setInterval(() => {
      if (this.#ports.isHidden() || this.#refCount <= 0) return
      this.#publish(this.#ports.now())
    }, this.#intervalMs)
  }

  #stopTicking(): void {
    if (this.#timer == null) return
    this.#ports.clearInterval(this.#timer)
    this.#timer = null
  }

  #publish(next: number): void {
    this.#currentNow = next
    for (const listener of [...this.#listeners]) {
      listener(next)
    }
  }
}

const clocksByInterval = new Map<number, VisibleTickClock>()

function createDocumentClockPorts(): VisibleTickClockPorts {
  return {
    now: () => Date.now(),
    setInterval: (callback, intervalMs) => {
      if (typeof window !== 'undefined') return window.setInterval(callback, intervalMs)
      return setInterval(callback, intervalMs)
    },
    clearInterval: (handle) => {
      if (typeof window !== 'undefined') {
        window.clearInterval(handle as number)
        return
      }
      clearInterval(handle as ReturnType<typeof setInterval>)
    },
    isHidden: () => (typeof document !== 'undefined' ? document.hidden : false),
    addHiddenClass: () => {
      if (typeof document === 'undefined') return
      document.documentElement.classList.add(HIDDEN_CLASS)
    },
    removeHiddenClass: () => {
      if (typeof document === 'undefined') return
      document.documentElement.classList.remove(HIDDEN_CLASS)
    },
    subscribeVisibility: (listener) => {
      if (typeof document === 'undefined') return () => {}
      document.addEventListener('visibilitychange', listener)
      return () => document.removeEventListener('visibilitychange', listener)
    },
  }
}

function sharedClock(intervalMs: number): VisibleTickClock {
  const existing = clocksByInterval.get(intervalMs)
  if (existing) return existing
  const created = new VisibleTickClock(createDocumentClockPorts(), intervalMs)
  clocksByInterval.set(intervalMs, created)
  return created
}

export function useVisibleTickClock(intervalMs = 100): Ref<number> {
  const clock = sharedClock(intervalMs)
  const now = ref(clock.getNow())
  const stop = clock.subscribe((next) => {
    now.value = next
  })
  onScopeDispose(stop)
  return now
}
