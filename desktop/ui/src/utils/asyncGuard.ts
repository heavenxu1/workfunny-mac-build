/**
 * Monotonic versioned async cancellation guards for editor file/model switching
 * and keyed background UI tasks so out-of-order stale resolutions never overwrite
 * newer state.
 */

export interface AsyncGuardContext {
  readonly version: number
  readonly signal: AbortSignal
  isStale: () => boolean
  throwIfStale: () => void
}

export type AsyncGuardResult<T> =
  | { ok: true; value: T; version: number }
  | { ok: false; stale: true; version: number }

export interface LatestAsyncGuard {
  readonly currentVersion: number
  readonly isDisposed: boolean
  begin: () => AsyncGuardContext
  isStale: (version: number) => boolean
  run: <T>(task: (ctx: AsyncGuardContext) => Promise<T>) => Promise<AsyncGuardResult<T>>
  cancel: (reason?: unknown) => void
  dispose: () => void
}

export function isAbortLikeError(error: unknown): boolean {
  if (!error || typeof error !== 'object') return false
  const err = error as { name?: unknown; code?: unknown }
  return (
    err.name === 'AbortError' ||
    err.code === 'ABORT_ERR' ||
    err.code === 'ERR_ABORTED'
  )
}

export function createLatestAsyncGuard(): LatestAsyncGuard {
  let version = 0
  let disposed = false
  let activeController: AbortController | null = null

  const abortActive = (reason: unknown): void => {
    if (activeController && !activeController.signal.aborted) {
      activeController.abort(reason)
    }
    activeController = null
  }

  const isStale = (targetVersion: number): boolean => {
    return disposed || targetVersion !== version
  }

  const begin = (): AsyncGuardContext => {
    if (disposed) {
      version += 1
      const disposedController = new AbortController()
      disposedController.abort(new Error('AsyncGuard disposed'))
      return {
        version,
        signal: disposedController.signal,
        isStale: () => true,
        throwIfStale: () => {
          throw new DOMException('AsyncGuard disposed', 'AbortError')
        },
      }
    }

    abortActive(new DOMException('Superseded by newer async request', 'AbortError'))
    version += 1
    const myVersion = version
    const controller = new AbortController()
    activeController = controller

    const checkStale = (): boolean => {
      return disposed || myVersion !== version || controller.signal.aborted
    }

    return {
      version: myVersion,
      signal: controller.signal,
      isStale: checkStale,
      throwIfStale: () => {
        if (checkStale()) {
          throw new DOMException('Superseded by newer async request', 'AbortError')
        }
      },
    }
  }

  const run = async <T>(
    task: (ctx: AsyncGuardContext) => Promise<T>,
  ): Promise<AsyncGuardResult<T>> => {
    const ctx = begin()
    if (ctx.isStale()) {
      return { ok: false, stale: true, version: ctx.version }
    }

    try {
      const value = await task(ctx)
      if (ctx.isStale()) {
        return { ok: false, stale: true, version: ctx.version }
      }
      return { ok: true, value, version: ctx.version }
    } catch (error) {
      if (ctx.isStale() || isAbortLikeError(error)) {
        return { ok: false, stale: true, version: ctx.version }
      }
      throw error
    }
  }

  const cancel = (reason?: unknown): void => {
    version += 1
    abortActive(reason ?? new DOMException('Cancelled', 'AbortError'))
  }

  const dispose = (): void => {
    if (disposed) return
    disposed = true
    version += 1
    abortActive(new DOMException('Disposed', 'AbortError'))
  }

  return {
    get currentVersion() {
      return version
    },
    get isDisposed() {
      return disposed
    },
    begin,
    isStale,
    run,
    cancel,
    dispose,
  }
}

export class KeyedTaskRunner {
  private readonly guards = new Map<string, LatestAsyncGuard>()
  private disposed = false

  private getOrCreateGuard(key: string): LatestAsyncGuard {
    let guard = this.guards.get(key)
    if (!guard) {
      guard = createLatestAsyncGuard()
      this.guards.set(key, guard)
    }
    return guard
  }

  async run<T>(
    key: string,
    task: (ctx: AsyncGuardContext) => Promise<T>,
  ): Promise<AsyncGuardResult<T>> {
    if (this.disposed) {
      return { ok: false, stale: true, version: -1 }
    }
    return this.getOrCreateGuard(key).run(task)
  }

  isStale(key: string, version: number): boolean {
    if (this.disposed) return true
    const guard = this.guards.get(key)
    return guard ? guard.isStale(version) : true
  }

  getVersion(key: string): number {
    return this.guards.get(key)?.currentVersion ?? 0
  }

  cancel(key: string, reason?: unknown): void {
    this.guards.get(key)?.cancel(reason)
  }

  cancelAll(reason?: unknown): void {
    for (const guard of this.guards.values()) {
      guard.cancel(reason)
    }
  }

  dispose(): void {
    if (this.disposed) return
    this.disposed = true
    for (const guard of this.guards.values()) {
      guard.dispose()
    }
    this.guards.clear()
  }
}
