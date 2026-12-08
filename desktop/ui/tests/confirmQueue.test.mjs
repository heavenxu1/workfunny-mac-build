import test from 'node:test'
import assert from 'node:assert/strict'
import { registerHooks } from 'node:module'
import { dirname, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import {
  clearSessionToolConfirms,
  dequeueToolConfirm,
  enqueueToolConfirm,
  formatConfirmArguments,
  formatConfirmTarget,
} from '../src/utils/confirmQueue.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiSrcDir = resolve(__dirname, '../src')

function createMockChatHarness() {
  const listeners = new Map()
  const rpcCalls = []
  let abortResolve = null

  globalThis.__wfTestStub = {
    rpc: {
      on(event, handler) {
        if (!listeners.has(event)) listeners.set(event, [])
        listeners.get(event).push(handler)
      },
      call(method, params) {
        rpcCalls.push({ method, params })
        if (method === 'chat.abort') {
          return new Promise((res) => {
            abortResolve = res
          })
        }
        return Promise.resolve([])
      },
    },
    emit(event, payload) {
      for (const h of listeners.get(event) ?? []) {
        h(payload)
      }
    },
    resolveAbort() {
      abortResolve?.()
    },
    rpcCalls,
  }

  return globalThis.__wfTestStub
}

const hooks = registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier === 'pinia') {
      return { shortCircuit: true, url: 'wf-stub://pinia' }
    }
    if (specifier === 'vue') {
      return { shortCircuit: true, url: 'wf-stub://vue' }
    }
    if (specifier === '@/bridge/rpc') {
      return { shortCircuit: true, url: 'wf-stub://rpc' }
    }
    if (specifier === '@/utils/confirmQueue') {
      return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/confirmQueue.ts')).href, context)
    }
    if (specifier === '@/utils/frameBatcher') {
      return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/frameBatcher.ts')).href, context)
    }
    if (specifier === '@/utils/streamPacer') {
      return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/streamPacer.ts')).href, context)
    }
    if (specifier === '@/utils/turnTimeline') {
      return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/turnTimeline.ts')).href, context)
    }
    if (specifier === './auth' || specifier === './app' || specifier === './workspace' || specifier === './extensions') {
      return { shortCircuit: true, url: `wf-stub://${specifier.slice(2)}` }
    }
    return nextResolve(specifier, context)
  },
  load(url, context, nextLoad) {
    if (url === 'wf-stub://pinia') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const defineStore = (_id, setup) => () => setup()',
      }
    }
    if (url === 'wf-stub://vue') {
      return {
        shortCircuit: true,
        format: 'module',
        source: `
          export const ref = (v) => ({ value: v });
          export const computed = (fn) => ({ get value() { return fn() } });
        `,
      }
    }
    if (url === 'wf-stub://rpc') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const rpc = { on: (e, h) => globalThis.__wfTestStub.rpc.on(e, h), call: (m, p) => globalThis.__wfTestStub.rpc.call(m, p) };',
      }
    }
    if (url === 'wf-stub://auth') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const useAuthStore = () => ({ isAuthenticated: true, selectedModelId: "gpt-test" });',
      }
    }
    if (url === 'wf-stub://app') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const useAppStore = () => ({ activeView: "chat", authModalOpen: false, showToast: () => {} });',
      }
    }
    if (url === 'wf-stub://workspace') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });',
      }
    }
    if (url === 'wf-stub://extensions') {
      return {
        shortCircuit: true,
        format: 'module',
        source: 'export const useExtensionsStore = () => ({ resolveExpertName: () => null, ensureExpertCatalogLoaded: async () => {} });',
      }
    }
    return nextLoad(url, context)
  },
})

const { useChatStore } = await import(pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href)
hooks.deregister()

test('confirmQueue preserves FIFO order across 3 concurrent tool.confirmRequest events without loss', () => {
  let queue = []
  queue = enqueueToolConfirm(queue, {
    requestId: 'req-1',
    sessionId: 's1',
    toolName: 'read_file',
    reason: 'outside workspace',
    target: 'C:\\outside\\1.txt',
    argumentsJson: '{"path":"C:\\\\outside\\\\1.txt"}',
  })
  queue = enqueueToolConfirm(queue, {
    requestId: 'req-2',
    sessionId: 's1',
    toolName: 'read_file',
    reason: 'outside workspace',
    target: 'C:\\outside\\2.txt',
    argumentsJson: '{"path":"C:\\\\outside\\\\2.txt"}',
  })
  queue = enqueueToolConfirm(queue, {
    requestId: 'req-3',
    sessionId: 's1',
    toolName: 'run_command',
    reason: 'high risk',
    target: 'rm -rf ./dist',
    argumentsJson: '{"command":"rm -rf ./dist"}',
  })
  // Duplicate requestId must not duplicate queue entry
  queue = enqueueToolConfirm(queue, {
    requestId: 'req-2',
    sessionId: 's1',
    toolName: 'read_file',
  })

  assert.equal(queue.length, 3)
  assert.equal(formatConfirmTarget(queue[0]), 'C:\\outside\\1.txt')
  assert.match(formatConfirmArguments(queue[0]), /1\.txt/)

  const resolved = []
  for (let i = 0; i < 3; i++) {
    const { head, rest } = dequeueToolConfirm(queue)
    assert.ok(head)
    resolved.push(head.requestId)
    queue = rest
  }

  assert.deepEqual(resolved, ['req-1', 'req-2', 'req-3'])
  assert.equal(queue.length, 0)
})

test('clearSessionToolConfirms drops stale entries for ended/aborted session without affecting other sessions', () => {
  let queue = []
  queue = enqueueToolConfirm(queue, { requestId: 'a1', sessionId: 's1', toolName: 'read_file' })
  queue = enqueueToolConfirm(queue, { requestId: 'b1', sessionId: 's2', toolName: 'web_fetch' })
  queue = enqueueToolConfirm(queue, { requestId: 'a2', sessionId: 's1', toolName: 'run_command' })

  const cleaned = clearSessionToolConfirms(queue, 's1')
  assert.equal(cleaned.length, 1)
  assert.equal(cleaned[0].requestId, 'b1')
  assert.equal(cleaned[0].sessionId, 's2')
})

test('useChatStore synchronously clears questionQueue and browserHandoffQueue on done, error, streamInterrupted, and abort', async () => {
  const harness = createMockChatHarness()
  const store = useChatStore()
  store.init()

  const seedQueues = () => {
    harness.emit('tool.confirmRequest', { requestId: 'c-s1', sessionId: 's1', toolName: 'run_command' })
    harness.emit('tool.confirmRequest', { requestId: 'c-s2', sessionId: 's2', toolName: 'run_command' })
    harness.emit('chat.userQuestionRequest', { requestId: 'q-s1', sessionId: 's1', turnId: 't1', questions: [] })
    harness.emit('chat.userQuestionRequest', { requestId: 'q-s2', sessionId: 's2', turnId: 't2', questions: [] })
    harness.emit('browser.handoffRequested', { requestId: 'h-s1', sessionId: 's1', turnId: 't1', reason: 'login', instructions: 'login' })
    harness.emit('browser.handoffRequested', { requestId: 'h-s2', sessionId: 's2', turnId: 't2', reason: 'login', instructions: 'login' })
    harness.emit('sandbox.egressBlocked', { sessionId: 's1', host: 'blocked.example.com', port: 443, method: 'CONNECT', reason: 'not allowlisted', timestamp: '2026-12-03T00:00:00Z' })
    harness.emit('sandbox.egressBlocked', { sessionId: 's2', host: 'other.example.com', port: 443, method: 'CONNECT', reason: 'not allowlisted', timestamp: '2026-12-03T00:00:00Z' })
  }

  // 1. chat.done clears s1 synchronously while preserving s2
  seedQueues()
  store.activeSessionId.value = 's1'
  store.isStreaming.value = true
  harness.emit('chat.done', { sessionId: 's1' })
  assert.deepEqual(store.confirmQueue.value.map((x) => x.requestId), ['c-s2'])
  assert.deepEqual(store.questionQueue.value.map((x) => x.requestId), ['q-s2'])
  assert.deepEqual(store.browserHandoffQueue.value.map((x) => x.requestId), ['h-s2'])
  assert.deepEqual(store.sandboxEgressQueue.value.map((x) => x.host), ['other.example.com'])
  assert.equal(store.isStreaming.value, false)

  // Reset s2 entries too
  harness.emit('chat.done', { sessionId: 's2' })
  assert.equal(store.questionQueue.value.length, 0)
  assert.equal(store.browserHandoffQueue.value.length, 0)
  assert.equal(store.sandboxEgressQueue.value.length, 0)

  // 2. chat.error clears synchronously
  seedQueues()
  store.activeSessionId.value = 's1'
  store.isStreaming.value = true
  harness.emit('chat.error', { sessionId: 's1', message: 'boom' })
  assert.deepEqual(store.questionQueue.value.map((x) => x.requestId), ['q-s2'])
  assert.deepEqual(store.browserHandoffQueue.value.map((x) => x.requestId), ['h-s2'])
  assert.deepEqual(store.sandboxEgressQueue.value.map((x) => x.host), ['other.example.com'])
  harness.emit('chat.error', { sessionId: 's2', message: 'boom' })

  // 3. chat.streamInterrupted clears synchronously
  seedQueues()
  store.activeSessionId.value = 's1'
  store.isStreaming.value = true
  harness.emit('chat.streamInterrupted', { sessionId: 's1', reason: 'disconnect' })
  assert.deepEqual(store.questionQueue.value.map((x) => x.requestId), ['q-s2'])
  assert.deepEqual(store.browserHandoffQueue.value.map((x) => x.requestId), ['h-s2'])
  assert.deepEqual(store.sandboxEgressQueue.value.map((x) => x.host), ['other.example.com'])
  harness.emit('chat.streamInterrupted', { sessionId: 's2', reason: 'disconnect' })

  // 4. abort() clears queues synchronously BEFORE rpc.call('chat.abort') resolves
  seedQueues()
  store.activeSessionId.value = 's1'
  store.isStreaming.value = true
  const abortPromise = store.abort()
  assert.deepEqual(store.confirmQueue.value.map((x) => x.requestId), ['c-s2'])
  assert.deepEqual(store.questionQueue.value.map((x) => x.requestId), ['q-s2'])
  assert.deepEqual(store.browserHandoffQueue.value.map((x) => x.requestId), ['h-s2'])
  assert.deepEqual(store.sandboxEgressQueue.value.map((x) => x.host), ['other.example.com'])
  harness.resolveAbort()
  await abortPromise
  assert.equal(store.isStreaming.value, false)

  // 5. approveSandboxEgressDomain invokes RPC and removes matching host entry
  await store.approveSandboxEgressDomain('other.example.com', 's2')
  assert.equal(store.sandboxEgressQueue.value.length, 0)
  const approveCall = harness.rpcCalls.find((c) => c.method === 'sandbox.approveEgressDomain')
  assert.ok(approveCall)
  assert.deepEqual(approveCall.params, { host: 'other.example.com', sessionId: 's2' })
})
