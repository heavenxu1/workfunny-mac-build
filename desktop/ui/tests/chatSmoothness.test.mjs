import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { registerHooks } from 'node:module'
import { dirname, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { createDefaultFrameScheduler, createFrameBatcher } from '../src/utils/frameBatcher.ts'
import { createAdaptiveStreamPacer, sliceCodePointsPrefix } from '../src/utils/streamPacer.ts'
import { distanceFromBottom, nextStickToBottom, stepLerpScrollTop } from '../src/utils/scrollFollow.ts'
import {
  computeDiffStats,
  describeToolCall,
  extractCommandTailPreview,
  formatElapsed,
  formatToolDuration,
  isAwaitingModelOutput,
  isBareOpeningCodeFence,
  partitionToolDisplayItems,
  resolveWorkspaceToolPath,
  summarizeToolArguments,
} from '../src/utils/toolCardFormat.ts'
import {
  appendReasoningToTurn,
  appendSubagentToTurn,
  appendTextToTurn,
  appendToolTraceToTurn,
  finalizeActiveThinkingBlocks,
  hasActiveThinkingBlock,
  resolveTurnBlocks,
} from '../src/utils/turnTimeline.ts'
import { isPlanChecklistCompleted, resolvePlanChecklistExpanded } from '../src/utils/planChecklist.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiSrcDir = resolve(__dirname, '../src')

test('frameBatcher coalesces rapid chunks into one apply per frame and flushes synchronously on flushAll()', () => {
  let scheduledCallback = null
  let cancelledCount = 0
  const applied = []

  const batcher = createFrameBatcher(
    (key, text) => {
      applied.push({ key, text })
    },
    {
      request(cb) {
        scheduledCallback = cb
        return () => {
          cancelledCount += 1
          scheduledCallback = null
        }
      },
    },
  )

  for (let i = 0; i < 25; i += 1) {
    batcher.push('s1', `tok${i} `)
  }
  batcher.push('s2', 'other')

  assert.equal(applied.length, 0, 'must not apply before frame fires')
  assert.equal(batcher.hasPending(), true)
  assert.ok(scheduledCallback)

  scheduledCallback()
  assert.equal(applied.length, 2)
  assert.equal(applied[0].key, 's1')
  assert.equal(
    applied[0].text,
    Array.from({ length: 25 }, (_, i) => `tok${i} `).join(''),
  )
  assert.deepEqual(applied[1], { key: 's2', text: 'other' })
  assert.equal(batcher.hasPending(), false)

  // Counter-example: flushAll() before a terminal event cancels scheduled frame and avoids double apply
  batcher.push('s1', 'tail-A')
  batcher.push('s1', '-B')
  assert.ok(scheduledCallback)
  batcher.flushAll()
  assert.equal(cancelledCount, 1)
  assert.equal(scheduledCallback, null)
  assert.deepEqual(applied[2], { key: 's1', text: 'tail-A-B' })
  assert.equal(batcher.hasPending(), false)
})

test('frameBatcher fallback timer flushes even when requestAnimationFrame is throttled in hidden WebView', async () => {
  const origRaf = globalThis.requestAnimationFrame
  const origCancel = globalThis.cancelAnimationFrame
  // Simulate hidden/minimized window where rAF never invokes its callback
  globalThis.requestAnimationFrame = () => 999
  globalThis.cancelAnimationFrame = () => {}

  try {
    const applied = []
    const batcher = createFrameBatcher(
      (key, text) => applied.push({ key, text }),
      createDefaultFrameScheduler(20),
    )
    batcher.push('s-hidden', 'chunk-1-')
    batcher.push('s-hidden', 'chunk-2')

    await new Promise((r) => setTimeout(r, 45))
    assert.deepEqual(applied, [{ key: 's-hidden', text: 'chunk-1-chunk-2' }])
  } finally {
    globalThis.requestAnimationFrame = origRaf
    globalThis.cancelAnimationFrame = origCancel
  }
})

test('scrollFollow pauses on upward user scroll, ignores streaming content growth, and resumes near bottom', () => {
  // Near bottom -> stick stays true
  assert.equal(
    distanceFromBottom({ scrollTop: 925, scrollHeight: 1500, clientHeight: 500 }),
    75,
  )
  assert.equal(
    nextStickToBottom(false, 800, { scrollTop: 925, scrollHeight: 1500, clientHeight: 500 }),
    true,
  )

  // User scrolls up even slightly (e.g. 15px within 80px threshold) -> stick becomes false immediately (P1-2)
  assert.equal(
    nextStickToBottom(true, 990, { scrollTop: 975, scrollHeight: 1500, clientHeight: 500 }),
    false,
  )
  assert.equal(
    nextStickToBottom(true, 920, { scrollTop: 600, scrollHeight: 1500, clientHeight: 500 }),
    false,
  )

  // Counter-example: content grows during streaming (scrollHeight jumps 1500 -> 2000 while scrollTop has not decreased)
  // -> must NOT falsely disable stickToBottom!
  assert.equal(
    nextStickToBottom(true, 920, { scrollTop: 920, scrollHeight: 2000, clientHeight: 500 }),
    true,
  )

  // While already un-stuck, content growth keeps stickToBottom = false
  assert.equal(
    nextStickToBottom(false, 600, { scrollTop: 600, scrollHeight: 2000, clientHeight: 500 }),
    false,
  )
})

test('toolCardFormat formats durations, extracts safe summaries, detects bare code fences, and tracks post-tool thinking state', () => {
  assert.equal(formatToolDuration(18), '18 ms')
  assert.equal(formatToolDuration(4859), '4.86 s')
  assert.equal(formatToolDuration(12345), '12.3 s')
  assert.equal(formatToolDuration(125000), '2m 05s')
  assert.equal(formatToolDuration(-1), '')
  assert.equal(formatToolDuration(undefined), '')
  assert.equal(formatElapsed(420), '0.4 s')

  assert.equal(summarizeToolArguments('{"path":"desktop/ui/src/App.vue","startLine":1}'), 'desktop/ui/src/App.vue')
  assert.equal(summarizeToolArguments('{"pattern":"**/*.cs"}'), '**/*.cs')
  assert.equal(summarizeToolArguments('not-json'), '')
  assert.equal(summarizeToolArguments('["array"]'), '')
  const longArg = summarizeToolArguments(JSON.stringify({ command: 'x'.repeat(120) }))
  assert.equal(longArg.length, 80)
  assert.ok(longArg.endsWith('…'))

  // Bare opening code fence positive & counter-examples
  assert.equal(isBareOpeningCodeFence('```'), true)
  assert.equal(isBareOpeningCodeFence('```typescript'), true)
  assert.equal(isBareOpeningCodeFence('```python\n'), true)
  assert.equal(isBareOpeningCodeFence('~~~bash\r\n'), true)
  assert.equal(isBareOpeningCodeFence('```ts\nconst a = 1'), false)
  assert.equal(isBareOpeningCodeFence('```\n```'), false)
  assert.equal(isBareOpeningCodeFence('```inline```'), false)
  assert.equal(isBareOpeningCodeFence(''), false)

  // Post-tool blank gap: all tools finished, no content yet, still streaming -> awaiting output = true
  assert.equal(
    isAwaitingModelOutput({
      streaming: true,
      content: '',
      toolTraces: [{ id: 't1', toolName: 'read_file', status: 'success' }],
      subagents: [],
    }),
    true,
  )
  // Tool still running -> card itself shows spinner + live timer, so awaiting hint stays hidden
  assert.equal(
    isAwaitingModelOutput({
      streaming: true,
      content: '',
      toolTraces: [{ id: 't1', toolName: 'find_files', status: 'running' }],
      subagents: [],
    }),
    false,
  )
  // Visible content arrived -> cursor takes over, awaiting hint hides
  assert.equal(
    isAwaitingModelOutput({
      streaming: true,
      content: '你好',
      toolTraces: [{ id: 't1', toolName: 'read_file', status: 'success' }],
    }),
    false,
  )
  // Stream finished -> never awaiting
  assert.equal(
    isAwaitingModelOutput({
      streaming: false,
      content: '',
      toolTraces: [],
    }),
    false,
  )
})

test('useChatStore batches delta/progress updates and flushes synchronously before tool.start and chat.done', async () => {
  const listeners = new Map()
  globalThis.__wfSmoothStub = {
    rpc: {
      on(event, handler) {
        if (!listeners.has(event)) listeners.set(event, [])
        listeners.get(event).push(handler)
        return () => {}
      },
      call() {
        return Promise.resolve([])
      },
    },
    emit(event, payload) {
      for (const h of listeners.get(event) ?? []) h(payload)
    },
  }

  let listAssignCount = 0
  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-sm://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-sm://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-sm://rpc' }
      if (specifier === '@/utils/confirmQueue') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/confirmQueue.ts')).href, context)
      }
      if (specifier.startsWith('@/utils/')) {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, `${specifier.slice(2)}.ts`)).href, context)
      }
      if (specifier === '@/utils/turnTimeline') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/turnTimeline.ts')).href, context)
      }
      if (specifier === './auth' || specifier === './app' || specifier === './workspace' || specifier === './extensions') {
        return { shortCircuit: true, url: `wf-sm://${specifier.slice(2)}` }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-sm://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-sm://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: `
            export const ref = (initial) => {
              if (initial && typeof initial === 'object' && !Array.isArray(initial)) {
                const proxy = new Proxy(initial, {
                  set(target, prop, val) {
                    if (prop === 's-batch') globalThis.__wfOnBatchAssign?.();
                    target[prop] = val;
                    return true;
                  }
                });
                return { value: proxy };
              }
              return { value: initial };
            };
            export const computed = (fn) => ({ get value() { return fn() } });
          `,
        }
      }
      if (url === 'wf-sm://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const rpc = { on: (e, h) => globalThis.__wfSmoothStub.rpc.on(e, h), call: (m, p) => globalThis.__wfSmoothStub.rpc.call(m, p) };',
        }
      }
      if (url === 'wf-sm://auth') {
        return { shortCircuit: true, format: 'module', source: 'export const useAuthStore = () => ({ isAuthenticated: true, selectedModelId: "gpt-test" });' }
      }
      if (url === 'wf-sm://app') {
        return { shortCircuit: true, format: 'module', source: 'export const useAppStore = () => ({ activeView: "chat", authModalOpen: false, showToast: () => {} });' }
      }
      if (url === 'wf-sm://workspace') {
        return { shortCircuit: true, format: 'module', source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });' }
      }
      if (url === 'wf-sm://extensions') {
        return { shortCircuit: true, format: 'module', source: 'export const useExtensionsStore = () => ({ resolveExpertName: () => null, ensureExpertCatalogLoaded: async () => {} });' }
      }
      return nextLoad(url, context)
    },
  })

  globalThis.__wfOnBatchAssign = () => {
    listAssignCount += 1
  }

  const { useChatStore } = await import(
    `${pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href}?t=smooth`
  )
  hooks.deregister()

  const store = useChatStore()
  store.init()
  store.activeSessionId.value = 's-batch'
  store.isStreaming.value = true

  // Emit 20 deltas rapidly without waiting for timer -> coalesced!
  for (let i = 0; i < 20; i += 1) {
    globalThis.__wfSmoothStub.emit('chat.delta', { sessionId: 's-batch', text: `w${i} ` })
  }
  assert.equal(listAssignCount, 0, '20 synchronous deltas must not clone message list 20 times')

  // Emit tool.start -> flushes pending deltas synchronously BEFORE attaching running trace with startedAt
  globalThis.__wfSmoothStub.emit('tool.start', {
    sessionId: 's-batch',
    toolCallId: 'tc-1',
    toolName: 'find_files',
    argumentsJson: '{"pattern":"*.ts"}',
  })
  assert.equal(store.activeMessages.value.length, 1)
  assert.equal(
    store.activeMessages.value[0].content,
    Array.from({ length: 20 }, (_, i) => `w${i} `).join(''),
  )
  assert.equal(store.activeMessages.value[0].toolTraces.length, 1)
  assert.equal(typeof store.activeMessages.value[0].toolTraces[0].startedAt, 'number')

  // Emit 10 tool.progress chunks + tool.result + 5 trailing deltas + chat.done
  for (let i = 0; i < 10; i += 1) {
    globalThis.__wfSmoothStub.emit('tool.progress', {
      sessionId: 's-batch',
      toolCallId: 'tc-1',
      outputChunk: `line${i}\n`,
    })
  }
  globalThis.__wfSmoothStub.emit('tool.result', {
    sessionId: 's-batch',
    toolCallId: 'tc-1',
    status: 'completed',
    durationMs: 42,
  })
  for (let i = 0; i < 5; i += 1) {
    globalThis.__wfSmoothStub.emit('chat.delta', { sessionId: 's-batch', text: `end${i}` })
  }
  globalThis.__wfSmoothStub.emit('chat.done', { sessionId: 's-batch' })

  const finalMsg = store.activeMessages.value[0]
  assert.equal(finalMsg.streaming, false)
  assert.ok(finalMsg.content.endsWith('end0end1end2end3end4'))
  assert.equal(finalMsg.toolTraces[0].status, 'success')
  assert.equal(finalMsg.toolTraces[0].durationMs, 42)
  assert.ok(listAssignCount <= 8, `expected coalesced list updates (got ${listAssignCount} for 35 chunks + 3 lifecycle events)`)

  // Counter-example (P1-2): aborting / erroring mid-tool settles lingering 'running' traces & subagents so timers stop
  store.activeSessionId.value = 's-zombie'
  store.isStreaming.value = true
  globalThis.__wfSmoothStub.emit('tool.start', {
    sessionId: 's-zombie',
    toolCallId: 'tc-zombie',
    toolName: 'run_command',
    argumentsJson: '{"command":"sleep 10"}',
  })
  globalThis.__wfSmoothStub.emit('subagent.started', {
    sessionId: 's-zombie',
    subagentId: 'sub-zombie',
    role: 'Researcher',
    task: 'scan',
  })
  await store.abort()
  const abortedMsg = store.messages?.value?.['s-zombie']?.[0] ?? store.activeMessages.value[0]
  assert.equal(abortedMsg.streaming, false)
  assert.equal(abortedMsg.toolTraces[0].status, 'error', 'abort must settle running tool trace')
  assert.equal(typeof abortedMsg.toolTraces[0].durationMs, 'number', 'abort must record fallback durationMs')
  assert.equal(abortedMsg.subagents[0].status, 'error', 'abort must settle running subagent')

  // Counter-example (P2-4): deleting the active streaming session resets isStreaming
  store.sessions.value = [{ id: 's-del', title: 'del', modelId: 'gpt-test', updatedAt: '' }]
  store.activeSessionId.value = 's-del'
  store.isStreaming.value = true
  await store.deleteSession('s-del')
  assert.equal(store.isStreaming.value, false)
})

test('Component CSS & DOM contracts prevent active-transform jump, menu collision, nested buttons, and collapsed selection leak', () => {
  const chatVue = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf8')
  const toolCardVue = readFileSync(resolve(uiSrcDir, 'components/ToolCallCard.vue'), 'utf8')
  const subagentVue = readFileSync(resolve(uiSrcDir, 'components/SubagentGroup.vue'), 'utf8')

  // P1-1: centered jump-latest-btn preserves translateX(-50%) when :active and hides when any composer overlay is open
  assert.match(chatVue, /\.jump-latest-btn:not\(:disabled\):active\s*\{[^}]*translateX\(-50%\)\s+scale\(0\.97\)/s)
  assert.match(chatVue, /!anyComposerOverlayOpen/)
  assert.match(chatVue, /\.jump-fade-leave-active\s*\{[^}]*pointer-events:\s*none/s)

  // P2-3: ToolCallCard avoids invalid nested <button> inside <button>, uses .self on Enter/Space, and hides collapsed 0fr accordion
  assert.match(toolCardVue, /role="button"[\s\S]*?class="tool-header"/)
  assert.match(toolCardVue, /@keydown\.enter\.self\.prevent="toggleExpanded"/)
  assert.match(toolCardVue, /@keydown\.space\.self\.prevent="toggleExpanded"/)
  assert.doesNotMatch(toolCardVue, /<button[^>]*class="tool-header"/)
  assert.match(toolCardVue, /\.accordion-wrap\s*\{[^}]*visibility:\s*hidden/s)
  assert.match(subagentVue, /\.accordion-wrap\s*\{[^}]*visibility:\s*hidden/s)

  // P1-1 & P1-4: block cache key never delegates to msg.id mid-turn, and .user-actions renders on its own block row
  assert.match(chatVue, /const cacheKey = `\$\{msg\.id\}::\$\{blockId\}`/)
  assert.match(chatVue, /\.user-actions\s*\{[^}]*display:\s*flex/s)
})

test('turnTimeline preserves interleaved text/tools/subagents order and clean Markdown paragraph separation', () => {
  const msg = {
    id: 'ast_1',
    sessionId: 's1',
    role: 'assistant',
    content: '',
    createdAt: '',
    streaming: true,
    toolTraces: [],
    blocks: [],
  }

  appendTextToTurn(msg, '我先浏览目录结构：')
  appendToolTraceToTurn(msg, { id: 't1', callId: 't1', toolName: 'list_dir', status: 'success' })
  // Pure newline chunk between tools must NOT split consecutive tool traces into separate blocks (P2-1)
  appendTextToTurn(msg, '\n\n')
  appendToolTraceToTurn(msg, { id: 't2', callId: 't2', toolName: 'read_file', status: 'success' })
  // Duplicate tool call id must be ignored
  appendToolTraceToTurn(msg, { id: 't2', callId: 't2', toolName: 'read_file', status: 'success' })
  // Next step starts with leading newline + Markdown heading even though Step 1 had no trailing newline
  appendTextToTurn(msg, '\n')
  appendTextToTurn(msg, '# 项目架构总结')
  appendSubagentToTurn(msg, { id: 'sub1', role: 'Verifier', task: 'check', status: 'completed' })
  appendTextToTurn(msg, '验证通过。')

  assert.equal(msg.blocks.length, 5)
  assert.deepEqual(
    msg.blocks.map((b) => b.kind),
    ['text', 'tools', 'text', 'subagents', 'text'],
  )
  assert.equal(msg.blocks[0].content, '我先浏览目录结构：')
  assert.equal(msg.blocks[1].traces.length, 2)
  assert.equal(msg.blocks[2].content, '# 项目架构总结')
  assert.equal(msg.blocks[4].content, '验证通过。')
  assert.equal(msg.content, '我先浏览目录结构：\n\n# 项目架构总结\n\n验证通过。')

  // Legacy message fallback without msg.blocks
  const legacyBlocks = resolveTurnBlocks({
    id: 'leg_1',
    sessionId: 's1',
    role: 'assistant',
    content: 'Legacy text',
    createdAt: '',
    toolTraces: [{ id: 'lt1', toolName: 'read_file', status: 'success' }],
  })
  assert.deepEqual(legacyBlocks.map((b) => b.kind), ['tools', 'text'])
})

test('partitionToolDisplayItems groups >=2 explore calls and surfaces edits, commands, and errors individually', () => {
  const traces = [
    { id: '1', toolName: 'find_files', status: 'success', arguments: '{"pattern":"**/*.cs"}', durationMs: 4800 },
    { id: '2', toolName: 'read_file', status: 'success', arguments: '{"path":"README.md"}', durationMs: 18 },
    { id: '3', toolName: 'list_dir', status: 'success', arguments: '{"path":"src"}', durationMs: 64 },
    { id: '4', toolName: 'edit_file', status: 'success', arguments: '{"path":"src/App.vue"}', diff: '--- a\n+++ b\n@@ -1 +1,2 @@\n-old\n+new1\n+new2' },
    { id: '5', toolName: 'read_file', status: 'error', arguments: '{"path":"missing.ts"}' },
    { id: '6', toolName: 'rg_search', status: 'running', arguments: '{"query":"WebViewHub"}', startedAt: 1000 },
    { id: '7', toolName: 'find_files', status: 'running', arguments: '{"pattern":"*.vue"}', startedAt: 1200 },
  ]

  const items = partitionToolDisplayItems(traces)
  assert.equal(items.length, 4)
  assert.equal(items[0].kind, 'explore_group')
  assert.equal(items[0].traces.length, 3)
  assert.equal(items[0].isRunning, false)
  assert.match(items[0].headline, /已探索 3 项上下文/)

  // Edit tool stays prominent
  assert.equal(items[1].kind, 'single')
  assert.equal(items[1].trace.toolName, 'edit_file')
  const editDesc = describeToolCall('edit_file', items[1].trace.arguments)
  assert.equal(editDesc.verb, '编辑文件')
  assert.equal(editDesc.fileName, 'App.vue')
  assert.deepEqual(computeDiffStats(items[1].trace.diff), { added: 2, removed: 1 })

  // Failed read_file is NEVER hidden inside an explore group
  assert.equal(items[2].kind, 'single')
  assert.equal(items[2].trace.status, 'error')

  // Running explore group shows live progress detail
  assert.equal(items[3].kind, 'explore_group')
  assert.equal(items[3].isRunning, true)
  assert.equal(items[3].earliestStartedAt, 1000)
  assert.match(items[3].activeDetail, /查找文件/)

  // Path resolution & Repo vs Repo2 boundary check (P2-2) + command tail preview
  assert.deepEqual(resolveWorkspaceToolPath('src/App.vue', 'D:\\Work\\Repo'), {
    fullPath: 'D:\\Work\\Repo\\src\\App.vue',
    relativePath: 'src/App.vue',
    name: 'App.vue',
    withinWorkspace: true,
  })
  assert.equal(resolveWorkspaceToolPath('D:\\Work\\Repo2\\secret.ts', 'D:\\Work\\Repo').withinWorkspace, false)
  assert.equal(resolveWorkspaceToolPath('../outside.ts', 'D:\\Work\\Repo').withinWorkspace, false)
  assert.equal(extractCommandTailPreview('line1\n\nline2\nline3\nline4', 2), 'line3\nline4')

  // Lerp scroll chase converges smoothly and snaps large jumps
  const mid = stepLerpScrollTop(100, 200)
  assert.ok(mid.next > 100 && mid.next < 200)
  assert.equal(mid.settled, false)
  assert.deepEqual(stepLerpScrollTop(100, 900), { next: 900, settled: true })
})

test('adaptiveStreamPacer paces coarse Gemini bursts smoothly without splitting emojis and flushes cleanly on drain/background', () => {
  // Surrogate pair safety: never split multi-unit emoji code points
  const split = sliceCodePointsPrefix('A🚀B✨C', 2)
  assert.equal(split.head, 'A🚀')
  assert.equal(split.rest, 'B✨C')
  assert.equal(split.totalCodePoints, 5)

  let nextFrame = null
  let fakeNow = 1000
  const emitted = []
  const pacer = createAdaptiveStreamPacer(
    (key, chunk) => emitted.push({ key, chunk }),
    {
      now: () => fakeNow,
      canAnimate: () => true,
      scheduler: {
        request(cb) {
          nextFrame = cb
          return () => {
            nextFrame = null
          }
        },
      },
    },
  )

  // Tiny token (<= 2 code points) emits completely in 1 frame
  pacer.push('s1', '你好')
  assert.ok(nextFrame)
  fakeNow += 16
  nextFrame()
  assert.deepEqual(emitted, [{ key: 's1', chunk: '你好' }])
  assert.equal(pacer.hasPending(), false)

  // Coarse ~110-code-point Gemini chunk with emojis paces smoothly by dt (~0.7s @ 60fps, ~40 frames) without splitting emojis
  emitted.length = 0
  const burst = '这是一段来自 Gemini 上游网关的粗粒度多句合并文本块 🚀✨，用于验证客户端逐帧平滑匀速输出而不会整段瞬间蹦出。'.repeat(2)
  pacer.push('s1', burst)
  let frameCount = 0
  while (pacer.hasPending() && frameCount < 120) {
    assert.ok(nextFrame, 'frame must stay scheduled while buffer remains')
    fakeNow += 16.67
    frameCount += 1
    nextFrame()
  }
  assert.ok(frameCount >= 25 && frameCount <= 90, `expected natural readable dt pacing, got ${frameCount} frames`)
  assert.equal(emitted.map((e) => e.chunk).join(''), burst)
  for (const item of emitted) {
    assert.doesNotMatch(item.chunk, /[\uD800-\uDBFF]$|^[\uDC00-\uDFFF]/, 'must never emit lone UTF-16 surrogate')
  }

  // Frame-rate independence: 60Hz (16.67ms) vs 144Hz (6.94ms) produce near-identical char output over 250ms
  const runRateSample = (stepMs) => {
    let fNow = 5000
    let cb = null
    let out = ''
    const p = createAdaptiveStreamPacer(
      (_k, c) => {
        out += c
      },
      {
        now: () => fNow,
        canAnimate: () => true,
        scheduler: {
          request(fn) {
            cb = fn
            return () => {
              cb = null
            }
          },
        },
      },
    )
    p.push('rate', '高刷屏与六十赫兹帧率无关流式速度测试文本内容'.repeat(25))
    const endAt = fNow + 250
    while (cb && fNow < endAt) {
      fNow += stepMs
      const fn = cb
      cb = null
      fn()
    }
    return out.length
  }
  const charsAt60Hz = runRateSample(16.67)
  const charsAt144Hz = runRateSample(6.94)
  assert.ok(
    Math.abs(charsAt60Hz - charsAt144Hz) <= 12,
    `expected 60Hz (${charsAt60Hz}) and 144Hz (${charsAt144Hz}) to emit nearly identical counts over 250ms`,
  )

  // Background throttled frame (>= 65ms gap in non-DOM headless env) flushes entire buffer immediately
  emitted.length = 0
  pacer.push('s-bg', '后台窗口节流一次性补齐内容'.repeat(6))
  fakeNow += 100
  nextFrame()
  assert.equal(emitted.length, 1)
  assert.equal(pacer.hasPending(), false)

  // Counter-example: drainAndRun() + mid-drain flushAll() flushes remaining text and runs completion callback once
  emitted.length = 0
  let doneCount = 0
  pacer.push('s-done', '结尾剩余长段落平滑收尾测试文本内容'.repeat(4))
  pacer.drainAndRun('s-done', () => {
    doneCount += 1
  })
  fakeNow += 16
  nextFrame()
  assert.equal(doneCount, 0, 'must not mark done before buffer finishes draining')
  pacer.flushAll()
  assert.equal(doneCount, 1, 'flushAll must invoke pending drain completion callback immediately')
  assert.equal(emitted.map((e) => e.chunk).join(''), '结尾剩余长段落平滑收尾测试文本内容'.repeat(4))

  // Visible DOM render stall (even 500ms while document.hidden === false) clamps dt and keeps streaming instead of snap-dumping
  const origDoc = globalThis.document
  try {
    globalThis.document = { hidden: false }
    emitted.length = 0
    pacer.push('s-vis', '可见窗口渲染偶发慢帧仍保持流式逐帧输出测试'.repeat(6))
    fakeNow += 500
    nextFrame()
    assert.equal(emitted.length, 1)
    assert.equal(pacer.hasPending(), true, 'visible DOM 500ms stall must clamp dt and keep streaming instead of snap-dumping')

    // Hidden DOM (minimized/tray) flushes immediately
    globalThis.document = { hidden: true }
    fakeNow += 16
    nextFrame()
    assert.equal(pacer.hasPending(), false, 'hidden DOM must flush remainder immediately')
  } finally {
    globalThis.document = origDoc
  }

  // Counter-example (Audit P1): pushing a new chunk while prior turn is draining flushes prior turn & callback first
  emitted.length = 0
  let priorDoneOrder = -1
  pacer.push('s-turn', '第一轮尚未排空的长段落结尾内容'.repeat(4))
  pacer.drainAndRun('s-turn', () => {
    priorDoneOrder = emitted.length
  })
  pacer.push('s-turn', '新起')
  assert.equal(priorDoneOrder, 1, 'prior drain callback must fire right after prior text flushes and BEFORE Turn 2 text')
  fakeNow += 16
  nextFrame()
  assert.equal(emitted[emitted.length - 1].chunk, '新起')
})

test('turnTimeline & ThinkingBlock stream live reasoning, seal duration on tool/text transition, and avoid v-html', () => {
  const msg = {
    id: 'ast_think',
    sessionId: 's1',
    role: 'assistant',
    content: '',
    createdAt: '',
    streaming: true,
    toolTraces: [],
    blocks: [],
  }

  appendReasoningToTurn(msg, '\n', 1000)
  assert.equal(msg.blocks.length, 0, 'pure newline reasoning must not create empty block')

  appendReasoningToTurn(msg, '先检查目录与业务规范文档…', 1000)
  appendReasoningToTurn(msg, '确认模块划分。', 1200)
  assert.equal(hasActiveThinkingBlock(msg), true)
  assert.equal(msg.blocks.length, 1)
  assert.equal(msg.blocks[0].kind, 'thinking')
  assert.equal(msg.blocks[0].active, true)

  // Tool start seals Step 1 thinking block with elapsed durationMs
  appendToolTraceToTurn(msg, { id: 'tc1', callId: 'tc1', toolName: 'read_file', status: 'running' }, 2500)
  assert.equal(hasActiveThinkingBlock(msg), false)
  assert.equal(msg.blocks[0].active, false)
  assert.equal(msg.blocks[0].durationMs, 1500)

  // Step 2 thinking -> answer text seals Step 2 thinking
  appendReasoningToTurn(msg, '综合文档得出结论。', 3000)
  assert.equal(hasActiveThinkingBlock(msg), true)
  appendTextToTurn(msg, '以下是项目的核心规划：', 4200)
  assert.equal(hasActiveThinkingBlock(msg), false)
  assert.deepEqual(
    msg.blocks.map((b) => b.kind),
    ['thinking', 'tools', 'thinking', 'text'],
  )
  assert.equal(msg.blocks[2].durationMs, 1200)
  assert.equal(msg.content, '以下是项目的核心规划：')

  // Counter-example: abort/error mid-thinking seals active thinking via finalizeActiveThinkingBlocks
  appendReasoningToTurn(msg, '未完成的思考', 5000)
  assert.equal(hasActiveThinkingBlock(msg), true)
  finalizeActiveThinkingBlocks(msg, 5600)
  assert.equal(hasActiveThinkingBlock(msg), false)
  assert.equal(msg.blocks[4].durationMs, 600)

  const thinkingVue = readFileSync(resolve(uiSrcDir, 'components/ThinkingBlock.vue'), 'utf8')
  assert.doesNotMatch(thinkingVue, /v-html/, 'ThinkingBlock must render plain text without v-html')
  assert.match(thinkingVue, /\.accordion-wrap\s*\{[^}]*visibility:\s*hidden/s)
})

test('workspaceStore.openFileTab & openDiffPreviewTab trigger real Vue 3 Proxy reactivity instead of hanging on 正在读取文件…', async () => {
  const { computed: realComputed, watchEffect } = await import('vue')
  let resolveOpenFile = null
  let resolveDiffPreview = null

  globalThis.__wfWsRealVueRpc = {
    on() {
      return () => {}
    },
    call(method, params) {
      if (method === 'editor.openFile') {
        return new Promise((res) => {
          resolveOpenFile = () =>
            res({
              path: params.path,
              relativePath: 'docs/01-business-specification.md',
              content: '# FunnyPMS 业务规范\n核心流程说明',
              encoding: 'utf-8',
              hasBom: false,
              eol: '\n',
              mixedEolNormalized: false,
              etag: 'etag-spec-1',
              sizeBytes: 42,
              lastModifiedUtc: '2026-12-06T03:15:00Z',
              language: 'markdown',
            })
        })
      }
      if (method === 'editor.getDiffPreview') {
        return new Promise((res) => {
          resolveDiffPreview = () =>
            res({
              path: params.path,
              snapshotId: 'snap-1',
              originalContent: 'old',
              currentContent: 'new',
              unifiedDiff: '@@ -1 +1 @@\n-old\n+new',
              containsUserEdits: false,
              encodingName: 'utf-8',
              hunks: [],
            })
        })
      }
      if (method === 'lsp.didOpen') {
        return Promise.resolve({ accepted: false, documentOwner: 'Editor', version: 1, diagnosticsPending: false })
      }
      return Promise.resolve(null)
    },
    callShort() {
      return Promise.resolve(null)
    },
  }

  // Keep REAL 'vue' reactivity (ref / computed / Proxy) — only stub pinia, rpc, and sibling stores!
  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-realvue://pinia' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-realvue://rpc' }
      if (specifier === '@/utils/asyncGuard') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/asyncGuard.ts')).href, context)
      }
      if (specifier === '@/utils/fsEntries') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/fsEntries.ts')).href, context)
      }
      if (specifier === './app') return { shortCircuit: true, url: 'wf-realvue://app' }
      if (specifier === './chat') return { shortCircuit: true, url: 'wf-realvue://chat' }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-realvue://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-realvue://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const rpc = globalThis.__wfWsRealVueRpc;',
        }
      }
      if (url === 'wf-realvue://app') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'const state = { rightPanelCollapsed: true, showToast: () => {} }; export const useAppStore = () => state;',
        }
      }
      if (url === 'wf-realvue://chat') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const useChatStore = () => ({ bindActiveSessionWorkspace: () => {} });',
        }
      }
      return nextLoad(url, context)
    },
  })

  const { useWorkspaceStore } = await import(
    `${pathToFileURL(resolve(uiSrcDir, 'stores/workspace.ts')).href}?t=realvue`
  )
  hooks.deregister()

  const wsStore = useWorkspaceStore()
  wsStore.activeWorkspace.value = { id: 'ws-pms', name: 'FunnyPMS', path: 'D:\\FunnyPMS' }

  // Simulate RightPanel.vue template tracking activeFileTab.loading & content via real Vue reactivity
  const renderedStates = []
  const panelView = realComputed(() => {
    const tab = wsStore.activeFileTab.value
    if (!tab) return 'empty'
    if (tab.loading) return '正在读取文件...'
    if (tab.tabKind === 'diff') return `diff:${tab.diffPreview?.unifiedDiff ?? ''}`
    return tab.content
  })
  const stopWatch = watchEffect(
    () => {
      renderedStates.push(panelView.value)
    },
    { flush: 'sync' },
  )

  try {
    const openPromise = wsStore.openFileTab({
      name: '01-business-specification.md',
      path: 'D:\\FunnyPMS\\docs\\01-business-specification.md',
      relativePath: 'docs/01-business-specification.md',
    })

    // Immediately enters loading state
    assert.equal(panelView.value, '正在读取文件...')
    assert.ok(resolveOpenFile, 'editor.openFile must be called')
    resolveOpenFile()
    await openPromise

    // Must reactively transition out of '正在读取文件...' to the loaded file content!
    assert.equal(panelView.value, '# FunnyPMS 业务规范\n核心流程说明')
    assert.deepEqual(renderedStates, [
      'empty',
      '正在读取文件...',
      '# FunnyPMS 业务规范\n核心流程说明',
    ])

    // Same real-Vue Proxy reactivity check for openDiffPreviewTab
    const diffPromise = wsStore.openDiffPreviewTab('D:\\FunnyPMS\\docs\\01-business-specification.md', 'snap-1')
    assert.equal(panelView.value, '正在读取文件...')
    resolveDiffPreview()
    await diffPromise
    assert.equal(panelView.value, 'diff:@@ -1 +1 @@\n-old\n+new')
  } finally {
    stopWatch()
    wsStore.dispose()
  }
})

test('modelDisplay humanizes raw gateway IDs, preserves explicit labels, and picks accessible recommended model', async () => {
  const { formatModelDisplayName, inferModelCapabilityTag, pickRecommendedModelId } = await import(
    pathToFileURL(resolve(uiSrcDir, 'utils/modelDisplay.ts')).href
  )

  assert.equal(
    formatModelDisplayName({
      id: 'gemini-4-neon-medium',
      displayName: 'gemini-4-neon-medium',
      provider: 'google',
      maxContextTokens: 200000,
      supportsVision: true,
      supportsTools: true,
      creditMultiplier: 1,
    }),
    'Gemini 4 Neon · Medium',
  )

  assert.equal(
    formatModelDisplayName({
      id: 'glm-5.3-high',
      displayName: '',
      provider: 'zhipu',
      maxContextTokens: 128000,
      supportsVision: false,
      supportsTools: true,
      creditMultiplier: 1.5,
    }),
    'GLM-5.3 High',
  )

  // Preserves explicit curated Chinese/human display names
  assert.equal(
    formatModelDisplayName({
      id: 'qwen-max-latest',
      displayName: '通义千问 Max 旗舰版',
      provider: 'aliyun',
      maxContextTokens: 128000,
      supportsVision: true,
      supportsTools: true,
      creditMultiplier: 1.2,
    }),
    '通义千问 Max 旗舰版',
  )

  assert.equal(
    inferModelCapabilityTag({
      id: 'gemini-4-pro-orchestrator',
      displayName: 'gemini-4-pro-orchestrator',
      provider: 'google',
      maxContextTokens: 200000,
      supportsVision: true,
      supportsTools: true,
      creditMultiplier: 2,
    }),
    '旗舰全能',
  )

  // Counter-example: inaccessible models are skipped when picking smart default
  const chosen = pickRecommendedModelId([
    {
      id: 'locked-model',
      displayName: 'locked-model',
      provider: 'x',
      maxContextTokens: 128000,
      supportsVision: true,
      supportsTools: true,
      creditMultiplier: 1,
      accessible: false,
    },
    {
      id: 'gemini-4-neon-medium',
      displayName: 'gemini-4-neon-medium',
      provider: 'google',
      maxContextTokens: 200000,
      supportsVision: true,
      supportsTools: true,
      creditMultiplier: 1,
      accessible: true,
    },
  ])
  assert.equal(chosen, 'gemini-4-neon-medium')
  assert.equal(pickRecommendedModelId([]), 'glm-5.3-high')
  assert.equal(pickRecommendedModelId([], ''), '')
})

test('chatStore.renameSession trims & persists title and rolls back cleanly when RPC fails', async () => {
  const rpcCalls = []
  let shouldFail = false
  globalThis.__wfRenameStub = {
    rpc: {
      on() {
        return () => {}
      },
      async call(method, params) {
        rpcCalls.push({ method, params })
        if (method === 'chat.renameSession' && shouldFail) {
          throw new Error('DISK_FULL')
        }
        return {}
      },
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-rn://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-rn://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-rn://rpc' }
      if (specifier === './auth') return { shortCircuit: true, url: 'wf-rn://auth' }
      if (specifier === './app') return { shortCircuit: true, url: 'wf-rn://app' }
      if (specifier === './workspace') return { shortCircuit: true, url: 'wf-rn://workspace' }
      if (specifier === './extensions') return { shortCircuit: true, url: 'wf-rn://extensions' }
      if (specifier.startsWith('@/utils/')) {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, `${specifier.slice(2)}.ts`)).href, context)
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-rn://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-rn://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-rn://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const rpc = { on: (e, h) => globalThis.__wfRenameStub.rpc.on(e, h), call: (m, p) => globalThis.__wfRenameStub.rpc.call(m, p) };',
        }
      }
      if (url === 'wf-rn://auth') {
        return { shortCircuit: true, format: 'module', source: 'export const useAuthStore = () => ({ isAuthenticated: true, selectedModelId: "gpt-test" });' }
      }
      if (url === 'wf-rn://app') {
        return { shortCircuit: true, format: 'module', source: 'export const useAppStore = () => ({ activeView: "chat", authModalOpen: false, showToast: () => {} });' }
      }
      if (url === 'wf-rn://workspace') {
        return { shortCircuit: true, format: 'module', source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });' }
      }
      if (url === 'wf-rn://extensions') {
        return { shortCircuit: true, format: 'module', source: 'export const useExtensionsStore = () => ({ resolveExpertName: () => null, ensureExpertCatalogLoaded: async () => {} });' }
      }
      return nextLoad(url, context)
    },
  })

  const { useChatStore } = await import(
    `${pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href}?t=rename`
  )
  hooks.deregister()

  const store = useChatStore()
  store.sessions.value = [{ id: 's-1', title: '原始会话标题', modelId: 'gpt-test', updatedAt: '2026-12-06T00:00:00Z' }]

  // Positive: trims title and invokes chat.renameSession
  const ok = await store.renameSession('s-1', '  全新项目规划  ')
  assert.equal(ok, true)
  assert.equal(store.sessions.value[0].title, '全新项目规划')
  assert.equal(rpcCalls.length, 1)
  assert.deepEqual(rpcCalls[0], {
    method: 'chat.renameSession',
    params: { sessionId: 's-1', title: '全新项目规划' },
  })

  // Counter-example 1: blank title does not call RPC or overwrite
  const blankOk = await store.renameSession('s-1', '   ')
  assert.equal(blankOk, false)
  assert.equal(store.sessions.value[0].title, '全新项目规划')
  assert.equal(rpcCalls.length, 1)

  // Counter-example 2: RPC failure rolls back optimistic title
  shouldFail = true
  const failOk = await store.renameSession('s-1', '不会保存的标题')
  assert.equal(failOk, false)
  assert.equal(store.sessions.value[0].title, '全新项目规划')
})

test('Personal center hides gateway URL, ConfirmDialog enforces safe native <dialog>, and BillingModal exposes card redemption', () => {
  const settingsVue = readFileSync(resolve(uiSrcDir, 'components/SettingsModal.vue'), 'utf8')
  const confirmVue = readFileSync(resolve(uiSrcDir, 'components/ConfirmDialog.vue'), 'utf8')
  const sidebarVue = readFileSync(resolve(uiSrcDir, 'components/LeftSidebar.vue'), 'utf8')
  const billingVue = readFileSync(resolve(uiSrcDir, 'components/BillingTransactionsModal.vue'), 'utf8')
  const chatVue = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf8')

  // LLM Gateway URL must never be exposed to end-users in SettingsModal
  assert.doesNotMatch(settingsVue, /endpointDraft/)
  assert.doesNotMatch(settingsVue, /type="url"/)
  assert.doesNotMatch(settingsVue, /云端\s*API\s*服务地址/)
  assert.match(settingsVue, /openBillingFromSettings\('redeem'\)/)
  assert.match(settingsVue, /appStore\.openBillingModal\(tab\)/)

  // Native <dialog> safety contract (showModal + autofocus on safe cancel + overscroll-behavior: contain)
  assert.match(confirmVue, /<dialog\b/)
  assert.match(confirmVue, /\.showModal\(\)/)
  assert.match(confirmVue, /value="cancel"[\s\S]*?autofocus/)
  assert.match(confirmVue, /overscroll-behavior:\s*contain/)

  // Sidebar routes destructive session delete through confirmDeleteSession + supports inline rename & redeem shortcut
  assert.match(sidebarVue, /confirmDeleteSession/)
  assert.match(sidebarVue, /startRenameSession/)
  assert.match(sidebarVue, /appStore\.openBillingModal\('redeem'\)/)

  // Billing modal includes card key redemption, pack overview, customer service, and ledger tabs
  assert.match(billingVue, /WF-XXXX-XXXX-XXXX/)
  assert.match(billingVue, /authStore\.redeemCode/)
  assert.match(billingVue, /专属客服购卡/)
  assert.match(billingVue, /积分档位说明/)

  // Composer model selector offers Smart Auto mode by default
  assert.match(chatVue, /智能自动/)
  assert.match(chatVue, /enableAutoModel/)
})

test('chatStore.selectSession switches warm sessions in 0ms and loads cold session messages + telemetry in parallel', async () => {
  const inFlightMethods = []
  let maxConcurrentCalls = 0
  let activeCalls = 0

  globalThis.__wfSelectStub = {
    rpc: {
      on() {
        return () => {}
      },
      async call(method, params) {
        inFlightMethods.push({ method, sessionId: params?.sessionId })
        activeCalls += 1
        if (activeCalls > maxConcurrentCalls) maxConcurrentCalls = activeCalls
        await new Promise((r) => setTimeout(r, 15))
        activeCalls -= 1
        if (method === 'chat.getSession') {
          return {
            messages: [
              { id: `m-${params.sessionId}`, sessionId: params.sessionId, role: 'user', content: 'hi', createdAt: '' },
            ],
          }
        }
        return []
      },
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-sel://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-sel://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-sel://rpc' }
      if (specifier === './auth') return { shortCircuit: true, url: 'wf-sel://auth' }
      if (specifier === './app') return { shortCircuit: true, url: 'wf-sel://app' }
      if (specifier === './workspace') return { shortCircuit: true, url: 'wf-sel://workspace' }
      if (specifier === './extensions') return { shortCircuit: true, url: 'wf-sel://extensions' }
      if (specifier.startsWith('@/utils/')) {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, `${specifier.slice(2)}.ts`)).href, context)
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-sel://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-sel://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-sel://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const rpc = { on: (e, h) => globalThis.__wfSelectStub.rpc.on(e, h), call: (m, p) => globalThis.__wfSelectStub.rpc.call(m, p) };',
        }
      }
      if (url === 'wf-sel://auth') {
        return { shortCircuit: true, format: 'module', source: 'export const useAuthStore = () => ({ isAuthenticated: true, selectedModelId: "gpt-test" });' }
      }
      if (url === 'wf-sel://app') {
        return { shortCircuit: true, format: 'module', source: 'export const useAppStore = () => ({ activeView: "chat", authModalOpen: false, showToast: () => {} });' }
      }
      if (url === 'wf-sel://workspace') {
        return { shortCircuit: true, format: 'module', source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });' }
      }
      if (url === 'wf-sel://extensions') {
        return { shortCircuit: true, format: 'module', source: 'export const useExtensionsStore = () => ({ resolveExpertName: () => null, ensureExpertCatalogLoaded: async () => {} });' }
      }
      return nextLoad(url, context)
    },
  })

  const { useChatStore } = await import(
    `${pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href}?t=select-parallel`
  )
  hooks.deregister()

  const store = useChatStore()

  // Cold session load fires getUsageLogs, getTraces, and getSession concurrently (3 parallel RPCs, not serial waterfall)
  await store.selectSession('s-cold')
  assert.equal(maxConcurrentCalls, 3, 'cold selectSession must parallelize getSession + getTraces + getUsageLogs')
  assert.equal(store.activeMessages.value.length, 1)

  // Warm session switch returns in 0 RPC calls when messages + telemetry are already cached
  const callsBeforeWarm = inFlightMethods.length
  await store.selectSession('s-cold')
  assert.equal(inFlightMethods.length, callsBeforeWarm, 'warm selectSession must skip redundant RPC waterfall')
})

test('Zero-jank workbench contracts: SPA view caching, v-memo, isolated LiveTurnTimer, offscreen content-visibility, IME guard, and native drag region', () => {
  const appVue = readFileSync(resolve(uiSrcDir, 'App.vue'), 'utf8')
  const chatVue = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf8')
  const titleBarVue = readFileSync(resolve(uiSrcDir, 'components/TitleBar.vue'), 'utf8')
  const rightPanelVue = readFileSync(resolve(uiSrcDir, 'components/RightPanel.vue'), 'utf8')
  const leftSidebarVue = readFileSync(resolve(uiSrcDir, 'components/LeftSidebar.vue'), 'utf8')

  // App.vue caches views via content-visibility: hidden + inert instead of slow mode="out-in" destroy/remount
  assert.doesNotMatch(appVue, /mode="out-in"/)
  assert.match(appVue, /content-visibility:\s*hidden/)
  assert.match(appVue, /@supports not \(content-visibility:\s*hidden\)/)
  assert.match(appVue, /:inert=/)

  // ChatWorkspace.vue isolates elapsed timer, memoizes message rows, defers offscreen rows, removes composer backdrop blur, and guards IME Enter
  assert.doesNotMatch(chatVue, /\bstreamClockMs\b/)
  assert.match(chatVue, /<LiveTurnTimer\b/)
  assert.match(chatVue, /\bv-memo=/)
  assert.match(chatVue, /content-visibility:\s*auto/)
  assert.match(chatVue, /contain-intrinsic-size:\s*auto\s+none\s+auto/)
  assert.doesNotMatch(chatVue, /class="composer-box liquid-glass"/)
  assert.match(chatVue, /field-sizing:\s*content/)
  assert.match(chatVue, /e\.isComposing\s*\|\|\s*e\.keyCode\s*===\s*229/)

  // TitleBar uses native Win32 app-region: drag and avoids double-firing maximize in WebView2
  assert.match(titleBarVue, /app-region:\s*drag/)
  assert.match(titleBarVue, /app-region:\s*no-drag/)
  assert.match(titleBarVue, /supportsNativeAppRegion/)

  // LeftSidebar & RightPanel isolate inner width to prevent text squishing and rAF-coalesce splitter drag
  assert.match(leftSidebarVue, /class="sidebar-inner"/)
  assert.match(rightPanelVue, /class="right-panel-inner"/)
  assert.match(rightPanelVue, /setRightPanelWidth\(latestWidth,\s*false\)/)
  assert.match(rightPanelVue, /setRightPanelWidth\(latestWidth,\s*true\)/)
})

test('Temporary session mode & soft exploration probe contracts allow workspace-free chat and calm FILE_NOT_FOUND cards', async () => {
  const { isSoftExplorationMiss } = await import(
    pathToFileURL(resolve(uiSrcDir, 'utils/toolCardFormat.ts')).href
  )

  // Positive: exploratory rg_search / read_file FILE_NOT_FOUND is classified as soft miss (stays collapsed)
  assert.equal(
    isSoftExplorationMiss({
      toolName: 'rg_search',
      status: 'error',
      output: '[TOOL_ERROR]\ncode: FILE_NOT_FOUND\nretryable: true\nsummary: Search target not found',
    }),
    true,
  )

  // Counter-examples: command failure or PERMISSION_DENIED must NOT be classified as soft miss
  assert.equal(
    isSoftExplorationMiss({
      toolName: 'run_command',
      status: 'error',
      output: '[TOOL_ERROR]\ncode: FILE_NOT_FOUND\nsummary: missing binary',
    }),
    false,
  )
  assert.equal(
    isSoftExplorationMiss({
      toolName: 'read_file',
      status: 'error',
      output: '[TOOL_ERROR]\ncode: PERMISSION_DENIED\nretryable: false',
    }),
    false,
  )

  const chatVue = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf8')
  const sidebarVue = readFileSync(resolve(uiSrcDir, 'components/LeftSidebar.vue'), 'utf8')
  const workspaceTs = readFileSync(resolve(uiSrcDir, 'stores/workspace.ts'), 'utf8')
  const chatTs = readFileSync(resolve(uiSrcDir, 'stores/chat.ts'), 'utf8')

  assert.match(chatVue, /临时会话（免选工作区）/)
  assert.match(chatVue, /handleSwitchToTemporaryMode/)
  assert.match(sidebarVue, /createQuickTemporarySession/)
  assert.match(workspaceTs, /function clearActiveWorkspace/)
  assert.match(chatTs, /function enterTemporarySessionMode/)
})

test('Session-scoped expert isolation resets on new session, restores on switch, and Markdown table keeps compact cells unwrapped', async () => {
  const sentPayloads = []
  let createdSeq = 0

  globalThis.__wfExpertStub = {
    rpc: {
      on() {
        return () => {}
      },
      async call(method, params) {
        if (method === 'chat.createSession') {
          createdSeq += 1
          return {
            id: `sess-exp-${createdSeq}`,
            title: params?.title || '新对话',
            modelId: params?.modelId || 'gpt-test',
            workspaceId: params?.workspaceId ?? null,
            expertId: params?.expertId ?? null,
            workMode: params?.workMode || 'standard',
            sessionKind: params?.temporary ? 'temporary' : 'chat',
            updatedAt: '2026-12-06T12:00:00Z',
          }
        }
        if (method === 'chat.send') {
          sentPayloads.push(params)
          return { sessionId: params.sessionId, turnId: 't1', userMessageId: 'u1', assistantMessageId: 'a1' }
        }
        return []
      },
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-exp://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-exp://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-exp://rpc' }
      if (specifier === './auth') return { shortCircuit: true, url: 'wf-exp://auth' }
      if (specifier === './app') return { shortCircuit: true, url: 'wf-exp://app' }
      if (specifier === './workspace') return { shortCircuit: true, url: 'wf-exp://workspace' }
      if (specifier === './extensions') return { shortCircuit: true, url: 'wf-exp://extensions' }
      if (specifier.startsWith('@/utils/')) {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, `${specifier.slice(2)}.ts`)).href, context)
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-exp://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-exp://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-exp://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const rpc = { on: (e, h) => globalThis.__wfExpertStub.rpc.on(e, h), call: (m, p) => globalThis.__wfExpertStub.rpc.call(m, p) };',
        }
      }
      if (url === 'wf-exp://auth') {
        return { shortCircuit: true, format: 'module', source: 'export const useAuthStore = () => ({ isAuthenticated: true, selectedModelId: "gpt-test" });' }
      }
      if (url === 'wf-exp://app') {
        return { shortCircuit: true, format: 'module', source: 'export const useAppStore = () => ({ activeView: "chat", authModalOpen: false, showToast: () => {} });' }
      }
      if (url === 'wf-exp://workspace') {
        return { shortCircuit: true, format: 'module', source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });' }
      }
      if (url === 'wf-exp://extensions') {
        return {
          shortCircuit: true,
          format: 'module',
          source: `export const useExtensionsStore = () => ({
            resolveExpertName: (id) => id === 'seed-dev-dotnet-architect' ? '.NET 10 首席架构师' : null,
            ensureExpertCatalogLoaded: async () => {},
          });`,
        }
      }
      return nextLoad(url, context)
    },
  })

  const { useChatStore } = await import(
    `${pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href}?t=expert-isolation`
  )
  hooks.deregister()

  const store = useChatStore()

  // 1. Creating an expert session binds expert to that session and updates composer state
  const sessA = await store.createSession('.NET 架构对话', 'seed-dev-dotnet-architect', {
    expertName: '.NET 10 首席架构师',
  })
  assert.equal(store.selectedExpertId.value, 'seed-dev-dotnet-architect')
  assert.equal(store.selectedExpertName.value, '.NET 10 首席架构师')

  // 2. Counter-example: creating a blank session resets expert to null (no cross-project leakage!)
  const sessB = await store.createSession('新对话')
  assert.equal(store.selectedExpertId.value, null)
  assert.equal(store.selectedExpertName.value, null)

  // 3. Switching back to Session A restores its bound expert automatically
  await store.selectSession(sessA.id)
  assert.equal(store.selectedExpertId.value, 'seed-dev-dotnet-architect')
  assert.equal(store.selectedExpertName.value, '.NET 10 首席架构师')

  // 4. Mid-session clear to default sends explicit '' so backend clears session.ExpertId & rolls epoch
  store.setSessionExpert(null, null)
  assert.equal(store.selectedExpertId.value, null)
  await store.sendMessage('切回默认通用助手')
  assert.equal(sentPayloads.length, 1)
  assert.equal(sentPayloads[0].expertId, '')

  // 5. Responsive Markdown table adds accessible scroll region + md-cell-compact only on short single-token cells
  const { renderMarkdown, sanitizeMarkdownHtml } = await import(
    pathToFileURL(resolve(uiSrcDir, 'utils/markdown.ts')).href
  )
  const tableHtml = renderMarkdown(
    '| 序号 | 玩法名称 | 规则说明 |\n| --- | --- | --- |\n| 10 | 商场大富翁 | 掷骰子走环形跑道并按圈数结算奖励 |\n',
  )
  assert.match(tableHtml, /<div class="md-table-wrap" tabindex="0" role="region" aria-label="数据表格">/)
  assert.match(tableHtml, /<td class="md-cell-compact">10<\/td>/)
  assert.match(tableHtml, /<td class="md-cell-compact">商场大富翁<\/td>/)
  assert.match(tableHtml, /<td>掷骰子走环形跑道并按圈数结算奖励<\/td>/)

  // Security counter-example: non-table tags cannot smuggle tabindex / role / aria-label
  const sanitizedSpoof = sanitizeMarkdownHtml('<p tabindex="0" role="alert" aria-label="spoof">hello</p>')
  assert.doesNotMatch(sanitizedSpoof, /tabindex=/)
  assert.doesNotMatch(sanitizedSpoof, /role=/)
  assert.doesNotMatch(sanitizedSpoof, /aria-label=/)
})

test('planChecklist Option A auto-collapses when all steps complete and turn finishes, and re-expands for active tasks', () => {
  const inProgress = [
    { id: '1', title: '读取小程序核心源码与配置', status: 'done' },
    { id: '2', title: '分析现有功能与潜在痛点', status: 'in_progress' },
    { id: '3', title: '整理并输出需求优化方案', status: 'pending' },
  ]
  const allDone = [
    { id: '1', title: '读取小程序核心源码与配置', status: 'done' },
    { id: '2', title: '分析现有功能与潜在痛点', status: 'done' },
    { id: '3', title: '整理并输出需求优化方案', status: 'done' },
  ]

  assert.equal(isPlanChecklistCompleted([]), false)
  assert.equal(isPlanChecklistCompleted(inProgress), false)
  assert.equal(isPlanChecklistCompleted(allDone), true)

  // New plan appears -> auto-expands
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: false,
      sessionChanged: false,
      steps: inProgress,
      prevStepsCount: 0,
      prevCompleted: false,
      isStreaming: true,
      prevStreaming: true,
    }),
    true,
  )

  // All 3/3 done while still streaming -> stays expanded until turn finishes
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: true,
      sessionChanged: false,
      steps: allDone,
      prevStepsCount: 3,
      prevCompleted: false,
      isStreaming: true,
      prevStreaming: true,
    }),
    true,
  )

  // Turn finishes with 3/3 done -> auto-collapses to single-line summary bar
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: true,
      sessionChanged: false,
      steps: allDone,
      prevStepsCount: 3,
      prevCompleted: true,
      isStreaming: false,
      prevStreaming: true,
    }),
    false,
  )

  // User manually expands completed checklist afterwards -> preserved when no transition occurs
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: true,
      sessionChanged: false,
      steps: allDone,
      prevStepsCount: 3,
      prevCompleted: true,
      isStreaming: false,
      prevStreaming: false,
    }),
    true,
  )

  // Switching sessions: completed plan starts collapsed, active plan starts expanded
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: true,
      sessionChanged: true,
      steps: allDone,
      prevStepsCount: 3,
      prevCompleted: false,
      isStreaming: false,
      prevStreaming: false,
    }),
    false,
  )
  assert.equal(
    resolvePlanChecklistExpanded({
      currentExpanded: false,
      sessionChanged: true,
      steps: inProgress,
      prevStepsCount: 3,
      prevCompleted: true,
      isStreaming: true,
      prevStreaming: false,
    }),
    true,
  )
})

test('chatStore telemetry/metadata events (chat.stepUsage, chat.sessionRenamed, chat.planUpdated) never kill deltaPacer streaming animation', async () => {
  const listeners = new Map()
  const emitRpc = (event, payload) => {
    const handlers = listeners.get(event) ?? []
    for (const fn of handlers) fn(payload)
  }

  let scheduledRaf = null
  const origRaf = globalThis.requestAnimationFrame
  const origCancelRaf = globalThis.cancelAnimationFrame
  const origDoc = globalThis.document
  globalThis.document = { hidden: false }
  globalThis.requestAnimationFrame = (cb) => {
    scheduledRaf = cb
    return 1
  }
  globalThis.cancelAnimationFrame = () => {
    scheduledRaf = null
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-stream://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-stream://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-stream://rpc' }
      if (specifier === './auth') return { shortCircuit: true, url: 'wf-stream://auth' }
      if (specifier === './app') return { shortCircuit: true, url: 'wf-stream://app' }
      if (specifier === './extensions') return { shortCircuit: true, url: 'wf-stream://extensions' }
      if (specifier === './workspace') return { shortCircuit: true, url: 'wf-stream://workspace' }
      if (specifier.startsWith('@/')) {
        return { shortCircuit: true, url: pathToFileURL(resolve(uiSrcDir, `${specifier.slice(2)}.ts`)).href }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-stream://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup();' }
      }
      if (url === 'wf-stream://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: `export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn(); } });`,
        }
      }
      if (url === 'wf-stream://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source: `
            const map = globalThis.__wfStreamListeners;
            export const rpc = {
              on(event, fn) {
                if (!map.has(event)) map.set(event, []);
                map.get(event).push(fn);
                return () => {};
              },
              async call() { return {}; },
            };
          `,
        }
      }
      if (url === 'wf-stream://auth') {
        return { shortCircuit: true, format: 'module', source: 'export const useAuthStore = () => ({ selectedModelId: "gemini-4-hydrogen-medium", refreshBilling: async () => {} });' }
      }
      if (url === 'wf-stream://app') {
        return { shortCircuit: true, format: 'module', source: 'export const useAppStore = () => ({ activeView: "chat", showToast() {} });' }
      }
      if (url === 'wf-stream://workspace') {
        return { shortCircuit: true, format: 'module', source: 'export const useWorkspaceStore = () => ({ activeWorkspace: null, refreshAll: async () => {} });' }
      }
      if (url === 'wf-stream://extensions') {
        return { shortCircuit: true, format: 'module', source: 'export const useExtensionsStore = () => ({ resolveExpertName: () => null, ensureExpertCatalogLoaded: async () => {} });' }
      }
      return nextLoad(url, context)
    },
  })

  globalThis.__wfStreamListeners = listeners
  try {
    const { useChatStore } = await import(
      `${pathToFileURL(resolve(uiSrcDir, 'stores/chat.ts')).href}?t=stream-non-flushing-events`
    )
    hooks.deregister()

    const store = useChatStore()
    store.init()
    store.activeSessionId.value = 'sess_stream'
    store.sessions.value = [{ id: 'sess_stream', title: '新对话', updatedAt: '' }]

    const fullReply = '这是一段模拟上游一次性吐出的长回复内容，用于验证 chat.stepUsage、chat.done 与 chat.sessionRenamed 连续到达时，deltaPacer 不会被提前同步冲刷，而是持续以 60fps 逐帧平滑流式输出。'.repeat(3)

    // 1. Coarse delta arrives, followed immediately by chat.stepUsage, chat.planUpdated, chat.done, chat.sessionRenamed
    emitRpc('chat.delta', { sessionId: 'sess_stream', delta: fullReply })
    emitRpc('chat.stepUsage', { sessionId: 'sess_stream', stepIndex: 1, promptTokens: 100, completionTokens: 200 })
    emitRpc('chat.planUpdated', { sessionId: 'sess_stream', steps: [{ id: '1', title: '完成分析', status: 'done' }] })
    emitRpc('chat.done', { sessionId: 'sess_stream', finishReason: 'stop' })
    emitRpc('chat.sessionRenamed', { sessionId: 'sess_stream', title: '流式验证会话' })

    // Sidebar title & usage logs updated immediately without snap-dumping assistant text
    assert.equal(store.sessions.value[0].title, '流式验证会话')
    assert.equal(store.activeUsageLogs.value.length, 1)
    assert.equal(store.activeMessages.value.length, 0, 'text must remain queued for animation frames, not snap-dumped synchronously')
    assert.ok(scheduledRaf, 'requestAnimationFrame must still be scheduled for smooth drain')

    // Step frame 1: only a paced slice appears, still streaming
    let frames = 0
    scheduledRaf()
    frames += 1
    assert.equal(store.activeMessages.value.length, 1)
    assert.ok(store.activeMessages.value[0].content.length > 0 && store.activeMessages.value[0].content.length < fullReply.length)
    assert.equal(store.activeMessages.value[0].streaming, true)

    // Drain remaining frames smoothly until complete
    while (scheduledRaf && frames < 160) {
      const cb = scheduledRaf
      scheduledRaf = null
      cb()
      frames += 1
    }
    assert.ok(frames >= 20, `expected smooth multi-frame pacing, got ${frames} frames`)
    assert.equal(store.activeMessages.value[0].content, fullReply)
    assert.equal(store.activeMessages.value[0].streaming, false)

    // 2. Counter-example: tool.start MUST flush queued text for that session only so text precedes the tool card
    emitRpc('chat.delta', { sessionId: 'sess_stream', delta: '我先读取一下配置文件，再继续为你分析。'.repeat(4) })
    emitRpc('chat.delta', { sessionId: 'sess_other', delta: '其他后台会话的正在流式输出的文本内容。'.repeat(4) })
    emitRpc('tool.start', { sessionId: 'sess_stream', toolCallId: 'tc_1', toolName: 'read_file' })

    const activeMsgs = store.activeMessages.value
    const latest = activeMsgs[activeMsgs.length - 1]
    assert.equal(latest.blocks[0].kind, 'text', 'pre-tool text must be flushed before tool card')
    assert.equal(latest.blocks[1].kind, 'tools', 'tool card must appear after flushed pre-tool text')
    store.activeSessionId.value = 'sess_other'
    assert.equal(store.activeMessages.value.length, 0, 'tool.start on sess_stream must not flush sess_other')
  } finally {
    delete globalThis.__wfStreamListeners
    globalThis.requestAnimationFrame = origRaf
    globalThis.cancelAnimationFrame = origCancelRaf
    globalThis.document = origDoc
  }
})
