import test from 'node:test'
import assert from 'node:assert/strict'
import { registerHooks } from 'node:module'
import { dirname, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { VisibleTickClock } from '../src/composables/useVisibleTickClock.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiSrcDir = resolve(__dirname, '../src')

function createClockHarness(options = {}) {
  let current = options.now ?? 1_000
  let hidden = options.hidden ?? false
  const classNames = new Set()
  const intervals = new Map()
  const visibilityListeners = new Set()
  let nextId = 1
  let setIntervalCalls = 0
  let clearIntervalCalls = 0

  const clock = new VisibleTickClock(
    {
      now: () => current,
      setInterval: (callback, intervalMs) => {
        setIntervalCalls += 1
        const id = nextId
        nextId += 1
        intervals.set(id, { callback, intervalMs })
        return id
      },
      clearInterval: (handle) => {
        clearIntervalCalls += 1
        intervals.delete(handle)
      },
      isHidden: () => hidden,
      addHiddenClass: () => {
        classNames.add('is-window-hidden')
      },
      removeHiddenClass: () => {
        classNames.delete('is-window-hidden')
      },
      subscribeVisibility: (listener) => {
        visibilityListeners.add(listener)
        return () => {
          visibilityListeners.delete(listener)
        }
      },
    },
    100,
  )

  return {
    clock,
    classNames,
    intervals,
    visibilityListeners,
    get setIntervalCalls() {
      return setIntervalCalls
    },
    get clearIntervalCalls() {
      return clearIntervalCalls
    },
    setNow(value) {
      current = value
    },
    setHidden(value) {
      hidden = value
    },
    emitVisibility() {
      for (const listener of [...visibilityListeners]) listener()
    },
  }
}

function createScheduler() {
  const timers = []
  let scheduleCalls = 0
  return {
    timers,
    get scheduleCalls() {
      return scheduleCalls
    },
    schedule(callback, delayMs) {
      scheduleCalls += 1
      const handle = { callback, delayMs, cancelled: false, fired: false }
      timers.push(handle)
      return handle
    },
    cancel(handle) {
      handle.cancelled = true
    },
    fireNext() {
      const handle = timers.find((item) => !item.fired && !item.cancelled)
      if (!handle) {
        throw new Error('expected a pending coalesce timer')
      }
      handle.fired = true
      handle.callback()
    },
  }
}

function installWorkspaceImportHooks() {
  return registerHooks({
    resolve(specifier, context, nextResolve) {
      const parent = context.parentURL ?? ''
      if (!parent.includes('/stores/workspace.ts')) {
        return nextResolve(specifier, context)
      }
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-w004://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-w004://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-w004://rpc' }
      if (specifier === '@/utils/asyncGuard') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/asyncGuard.ts')).href, context)
      }
      if (specifier === '@/utils/fsEntries') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/fsEntries.ts')).href, context)
      }
      if (specifier === './app' || specifier === './chat') {
        return { shortCircuit: true, url: `wf-w004://${specifier.slice(2)}` }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-w004://pinia') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const defineStore = (_id, setup) => () => setup();',
        }
      }
      if (url === 'wf-w004://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-w004://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'export const isUserDeclinedError = () => false; export const rpc = { on() { return () => {} }, call() { return Promise.resolve({}) }, callShort() { return Promise.resolve({}) } };',
        }
      }
      if (url === 'wf-w004://app') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const useAppStore = () => ({ showToast() {}, rightPanelCollapsed: true });',
        }
      }
      if (url === 'wf-w004://chat') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const useChatStore = () => ({ bindActiveSessionWorkspace() {} });',
        }
      }
      return nextLoad(url, context)
    },
  })
}

test('hidden window stops ticks and becoming visible aligns to injected now without catch-up', () => {
  const alreadyHidden = createClockHarness({ hidden: true, now: 2_000 })
  alreadyHidden.clock.subscribe(() => {})
  assert.equal(alreadyHidden.setIntervalCalls, 0, 'a hidden window must not start an interval')
  assert.equal(alreadyHidden.intervals.size, 0)
  assert.equal(alreadyHidden.classNames.has('is-window-hidden'), true)

  const harness = createClockHarness({ now: 1_000 })
  const samples = []
  const stop = harness.clock.subscribe((value) => {
    samples.push(value)
  })
  assert.deepEqual(samples, [1_000])
  assert.equal(harness.classNames.has('is-window-hidden'), false)
  assert.equal(harness.intervals.size, 1)
  assert.equal([...harness.intervals.values()][0].intervalMs, 100)

  const visibleTick = [...harness.intervals.values()][0].callback
  harness.setNow(1_300)
  visibleTick()
  assert.equal(harness.clock.getNow(), 1_300)

  harness.setHidden(true)
  harness.setNow(9_000)
  harness.emitVisibility()
  assert.equal(harness.classNames.has('is-window-hidden'), true)
  assert.equal(harness.intervals.size, 0, 'hiding the window must clear the interval')
  visibleTick()
  assert.equal(harness.clock.getNow(), 1_300, 'hidden time must not be replayed as ticks')
  assert.deepEqual(samples, [1_000, 1_300])

  harness.setHidden(false)
  harness.setNow(9_500)
  harness.emitVisibility()
  assert.equal(harness.classNames.has('is-window-hidden'), false)
  assert.equal(harness.clock.getNow(), 9_500, 'becoming visible aligns immediately to injected now')
  assert.deepEqual(samples, [1_000, 1_300, 9_500])
  assert.equal(harness.intervals.size, 1)
  assert.equal(harness.setIntervalCalls, 2, 'resume creates one interval, not a catch-up burst')
  stop()
  assert.equal(harness.intervals.size, 0)
  assert.equal(harness.visibilityListeners.size, 0)
})

test('visible interval callback still advances now', () => {
  const harness = createClockHarness({ now: 4_000 })
  let seen = 0
  const stop = harness.clock.subscribe((value) => {
    seen = value
  })
  assert.equal(seen, 4_000)
  assert.equal(harness.classNames.has('is-window-hidden'), false)
  assert.equal(harness.intervals.size, 1)
  assert.equal([...harness.intervals.values()][0].intervalMs, 100)

  harness.setNow(4_250)
  ;[...harness.intervals.values()][0].callback()
  assert.equal(harness.clock.getNow(), 4_250)
  assert.equal(seen, 4_250)
  stop()
  assert.equal(harness.intervals.size, 0)
})

test('multiple subscribers share one interval until all are released', () => {
  const harness = createClockHarness({ now: 100 })
  const leaked = []
  const stopA = harness.clock.subscribe(() => {})
  const stopB = harness.clock.subscribe(() => {})
  const stopC = harness.clock.subscribe(() => {})
  leaked.push([...harness.intervals.values()][0].callback)

  assert.equal(harness.setIntervalCalls, 1)
  assert.equal(harness.intervals.size, 1)
  assert.equal(harness.visibilityListeners.size, 1)
  assert.equal([...harness.intervals.values()][0].intervalMs, 100)

  stopB()
  assert.equal(harness.intervals.size, 1, 'interval stays while any subscriber remains')
  assert.equal(harness.clearIntervalCalls, 0)
  stopA()
  assert.equal(harness.intervals.size, 1)
  stopC()
  assert.equal(harness.intervals.size, 0)
  assert.equal(harness.clearIntervalCalls, 1)
  assert.equal(harness.visibilityListeners.size, 0)
  assert.equal(harness.setIntervalCalls, 1)

  harness.setNow(9_999)
  leaked[0]()
  assert.equal(harness.clock.getNow(), 100, 'a cleared interval callback must not advance now')
})

test('fs change coalescer trailing 500ms window', async (t) => {
  const hooks = installWorkspaceImportHooks()
  try {
    const { createFsChangeCoalescer } = await import(
      pathToFileURL(resolve(uiSrcDir, 'stores/workspace.ts')).href + '?w004=1'
    )

    await t.test(
      '500ms cooldown merges distinct changedPaths into one flush and keeps overflow',
      async () => {
        const flushes = []
        const scheduler = createScheduler()
        const coalescer = createFsChangeCoalescer({
          schedule: scheduler.schedule,
          cancel: scheduler.cancel,
          onFlush: (batch) => {
            flushes.push(batch)
          },
        })

        const window1 = [
          coalescer.push({
            changedPaths: ['src/a.ts'],
            overflow: false,
            workspacePath: 'D:\\ws',
          }),
          coalescer.push({ changedPaths: ['src/b.ts'], overflow: false }),
          coalescer.push({ changedPaths: ['src/c.ts'], overflow: true }),
        ]
        assert.equal(flushes.length, 0, 'trailing window must not flush on the leading edge')
        assert.equal(scheduler.scheduleCalls, 1)
        assert.equal(scheduler.timers[0].delayMs, 500)
        assert.equal(scheduler.timers[0].cancelled, false)

        scheduler.fireNext()
        await Promise.all(window1)

        assert.equal(flushes.length, 1)
        assert.deepEqual(flushes[0].changedPaths, ['src/a.ts', 'src/b.ts', 'src/c.ts'])
        assert.equal(flushes[0].overflow, true)
        assert.equal(flushes[0].reconcileAll, true)
        assert.equal(flushes[0].workspacePath, 'D:\\ws')
        assert.equal(scheduler.scheduleCalls, 1)

        const next = coalescer.push({ changedPaths: ['src/d.ts'], overflow: false })
        assert.equal(flushes.length, 1, 'a new batch waits for its own window')
        assert.equal(scheduler.scheduleCalls, 2)
        assert.equal(scheduler.timers[1].delayMs, 500)
        scheduler.fireNext()
        await next

        assert.equal(flushes.length, 2)
        assert.deepEqual(flushes[1].changedPaths, ['src/d.ts'])
        assert.equal(flushes[1].overflow, false)
        assert.equal(flushes[1].reconcileAll, false)
        assert.equal(flushes[1].workspacePath, undefined)
      },
    )

    await t.test(
      'empty changedPaths in the same window still requests reconcile-all without dropping paths',
      async () => {
        const flushes = []
        const scheduler = createScheduler()
        const coalescer = createFsChangeCoalescer({
          schedule: scheduler.schedule,
          cancel: scheduler.cancel,
          onFlush: (batch) => {
            flushes.push(batch)
          },
        })

        const pending = [
          coalescer.push({ changedPaths: ['src/e.ts'], overflow: false, workspacePath: 'D:\\ws' }),
          coalescer.push({ changedPaths: [], overflow: false }),
          coalescer.push({ overflow: false }),
        ]
        assert.equal(scheduler.scheduleCalls, 1)
        assert.equal(scheduler.timers[0].delayMs, 500)
        scheduler.fireNext()
        await Promise.all(pending)

        assert.equal(flushes.length, 1)
        assert.deepEqual(flushes[0].changedPaths, ['src/e.ts'])
        assert.equal(flushes[0].overflow, false)
        assert.equal(flushes[0].reconcileAll, true)
        assert.equal(flushes[0].workspacePath, 'D:\\ws')
      },
    )

    await t.test('dispose cancels a pending coalesce timer without flushing', async () => {
      const flushes = []
      const scheduler = createScheduler()
      const coalescer = createFsChangeCoalescer({
        schedule: scheduler.schedule,
        cancel: scheduler.cancel,
        onFlush: (batch) => {
          flushes.push(batch)
        },
      })

      const pending = coalescer.push({ changedPaths: ['src/z.ts'], overflow: false })
      const handle = scheduler.timers[0]
      coalescer.dispose()
      assert.equal(handle.cancelled, true)
      await pending
      handle.callback()
      assert.equal(flushes.length, 0)

      const ignored = coalescer.push({ changedPaths: ['src/after.ts'], overflow: false })
      await ignored
      assert.equal(scheduler.scheduleCalls, 1)
      assert.equal(flushes.length, 0)
    })
  } finally {
    hooks.deregister()
  }
})
