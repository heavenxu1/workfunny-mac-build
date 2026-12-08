import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { registerHooks } from 'node:module'
import { dirname, resolve } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import {
  RpcBridgeClient,
  SHARED_BUFFER_THRESHOLD_BYTES,
  SHORT_TIMEOUT_MS,
} from '../src/bridge/rpc.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiSrcDir = resolve(__dirname, '../src')

test('rpc.ts constants and devFallback write-method DEV_UNSUPPORTED boundary', async () => {
  assert.ok(SHORT_TIMEOUT_MS >= 3000 && SHORT_TIMEOUT_MS <= 5000, 'SHORT_TIMEOUT_MS must be 3000-5000ms')
  assert.equal(SHARED_BUFFER_THRESHOLD_BYTES, 1_048_576)

  const client = new RpcBridgeClient()
  assert.equal(client.isWebView, false)

  // Positive: read-only preview RPCs succeed in devFallback
  const settings = await client.call('app.getSettings')
  assert.ok(settings && typeof settings.theme === 'string')

  const hb = await client.callShort('app.heartbeat', { windowKind: 'main' })
  assert.equal(hb.ok, true)

  const opened = await client.call('editor.openFile', { path: 'src/demo.ts' })
  assert.equal(opened.encoding, 'utf-8')
  assert.equal(typeof opened.etag, 'string')

  const stat = await client.call('editor.stat', { paths: ['src/demo.ts'] })
  assert.equal(stat.items.length, 1)
  assert.equal(stat.items[0].exists, true)

  const diff = await client.call('editor.getDiffPreview', { path: 'src/demo.ts' })
  assert.equal(diff.containsUserEdits, false)

  // Positive: devFallback lsp.* read/sync shapes match C# Lsp* DTOs strictly
  const lspStatus = await client.call('lsp.status', { workspacePath: 'D:\\ws' })
  assert.equal(lspStatus.workspacePath, 'D:\\ws')
  assert.equal(lspStatus.workspaceTrusted, false)
  assert.deepEqual(lspStatus.activeLanguages, [])
  assert.equal('isTrusted' in lspStatus, false)

  const lspDiag = await client.call('lsp.diagnostics', { path: 'src/demo.ts' })
  assert.equal(lspDiag.path, 'src/demo.ts')
  assert.equal(lspDiag.source, 'browser-dev')
  assert.deepEqual(lspDiag.diagnostics, [])
  assert.equal('degraded' in lspDiag, false)

  const lspDefs = await client.call('lsp.definition', { path: 'src/demo.ts', line: 1, character: 1 })
  assert.deepEqual(lspDefs, { locations: [], source: 'browser-dev', bufferDirty: false })

  const lspSyms = await client.call('lsp.symbols', { path: 'src/demo.ts' })
  assert.deepEqual(lspSyms, { symbols: [], source: 'browser-dev' })

  const lspComp = await client.call('lsp.completion', { path: 'src/demo.ts', line: 1, character: 1 })
  assert.deepEqual(lspComp, { items: [], isIncomplete: false, source: 'browser-dev', documentVersion: null })

  const lspHover = await client.call('lsp.hover', { path: 'src/demo.ts', line: 1, character: 1 })
  assert.deepEqual(lspHover, { found: false, markdown: '', source: 'browser-dev', bufferDirty: false })

  const lspSync = await client.call('lsp.didOpen', { path: 'src/demo.ts', languageId: 'typescript', text: '', version: 1 })
  assert.deepEqual(lspSync, { accepted: false, documentOwner: 'Editor', version: 1, diagnosticsPending: false })

  const lspClose = await client.call('lsp.didClose', { path: 'src/demo.ts' })
  assert.deepEqual(lspClose, { closed: false, documentOwner: 'None' })

  // Negative counter-example: ALL write/mutation RPCs throw DEV_UNSUPPORTED in devFallback
  const writeMethods = [
    'editor.saveFile',
    'fs.saveFile',
    'fs.undo',
    'fs.undoSnapshot',
    'workspace.trust',
    'hooks.trustWorkspace',
    'ext.saveMcp',
    'ext.toggleMcp',
    'ext.deleteMcp',
    'ext.importMcpJson',
    'ext.installPlugin',
    'ext.trustPluginHooks',
    'app.installUpdate',
  ]

  for (const method of writeMethods) {
    await assert.rejects(
      () => client.call(method, { path: 'README.md' }),
      (err) => {
        assert.ok(err instanceof Error)
        assert.equal(err.code, 'DEV_UNSUPPORTED', `${method} must fail with code DEV_UNSUPPORTED`)
        assert.match(err.message, /DEV_UNSUPPORTED/)
        return true
      },
    )
  }
})

test('rpc.ts WebView cancel transport ({ type: "cancel", id }), AbortSignal, timeout cleanup, and SharedBuffer releaseBuffer', async () => {
  const originalWindow = globalThis.window
  const posted = []
  const releasedBuffers = []
  const listeners = new Map()

  globalThis.window = {
    chrome: {
      webview: {
        postMessage(msg) {
          posted.push(msg)
        },
        addEventListener(type, fn) {
          if (!listeners.has(type)) listeners.set(type, new Set())
          listeners.get(type).add(fn)
        },
        removeEventListener(type, fn) {
          listeners.get(type)?.delete(fn)
        },
        releaseBuffer(buf) {
          releasedBuffers.push(buf)
        },
      },
    },
  }

  try {
    const client = new RpcBridgeClient()
    assert.equal(client.isWebView, true)

    // 1. Pre-aborted signal rejects immediately without posting
    const preAborted = new AbortController()
    preAborted.abort()
    await assert.rejects(
      () => client.call('lsp.completion', { path: 'a.ts' }, { timeoutMs: 4000, signal: preAborted.signal }),
      (err) => err?.name === 'AbortError',
    )
    assert.equal(posted.length, 0)

    // 2. Active request aborted mid-flight posts { type: 'cancel', id }, rejects AbortError, and ignores late reply
    const controller = new AbortController()
    const pendingCall = client.call('lsp.completion', { path: 'a.ts' }, { timeoutMs: 4000, signal: controller.signal })
    assert.equal(posted.length, 1)
    assert.equal(posted[0].type, 'req')
    assert.equal(posted[0].method, 'lsp.completion')
    const reqId = posted[0].id

    controller.abort()
    await assert.rejects(
      () => pendingCall,
      (err) => err?.name === 'AbortError',
    )

    assert.equal(posted.length, 2)
    assert.deepEqual(posted[1], { type: 'cancel', id: reqId })

    // Late response after cancel must be safely ignored
    for (const fn of listeners.get('message') ?? []) {
      fn({ data: { type: 'res', id: reqId, ok: true, data: { items: [] } } })
    }

    // 3. Backward-compatible numeric timeoutMs rejects on timeout
    await assert.rejects(
      () => client.call('lsp.hover', { path: 'a.ts' }, 25),
      /RPC timeout \(lsp\.hover\)/,
    )

    // 4. SharedBuffer downlink always invokes releaseBuffer() in finally (valid & malformed JSON)
    const okPayload = new TextEncoder().encode(
      JSON.stringify({ type: 'res', id: 'sb-req-1', ok: true, data: { ok: true } }),
    )
    const okBuf = okPayload.buffer.slice(0)
    for (const fn of listeners.get('sharedbufferreceived') ?? []) {
      fn({
        getBuffer: () => okBuf,
        additionalData: JSON.stringify({ sharedBuffer: true, byteLength: okPayload.byteLength }),
      })
    }
    assert.equal(releasedBuffers.length, 1)
    assert.equal(releasedBuffers[0], okBuf)

    const badBuf = new TextEncoder().encode('{not-valid-json').buffer
    for (const fn of listeners.get('sharedbufferreceived') ?? []) {
      fn({
        getBuffer: () => badBuf,
        additionalData: { sharedBuffer: true, byteLength: badBuf.byteLength },
      })
    }
    assert.equal(releasedBuffers.length, 2)
    assert.equal(releasedBuffers[1], badBuf)

    client.destroy()
  } finally {
    globalThis.window = originalWindow
  }
})

test('workspace.ts: editor.openFile/saveFile, self-echo suppression, dirty conflict protection, overflow stat, asyncGuard, and Diff preview', async () => {
  const listeners = new Map()
  const rpcCalls = []
  const toasts = []

  const diskFiles = new Map([
    [
      'D:\\ws\\src\\index.ts',
      {
        content: 'export const v = 1\n',
        etag: 'etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
    [
      'D:\\ws\\src\\other.ts',
      {
        content: 'export const other = true\n',
        etag: 'etag-other-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
  ])

  let delayedFirstOpenResolve = null
  let delayNextOpen = false

  globalThis.__wfWsTestStub = {
    rpc: {
      on(event, handler) {
        if (!listeners.has(event)) listeners.set(event, new Set())
        listeners.get(event).add(handler)
        return () => listeners.get(event)?.delete(handler)
      },
      call(method, params) {
        rpcCalls.push({ method, params })
        if (method === 'fs.listWorkspaces') {
          return Promise.resolve({
            workspaces: [{ id: 'ws-1', path: 'D:\\ws', name: 'ws' }],
            activeWorkspaceId: 'ws-1',
          })
        }
        if (method === 'fs.listDir') {
          return Promise.resolve({
            entries: [
              { name: 'index.ts', path: 'D:\\ws\\src\\index.ts', relativePath: 'src/index.ts', isDirectory: false },
            ],
          })
        }
        if (method === 'workspace.getTrustStatus') {
          return Promise.resolve({ workspacePath: 'D:\\ws', canonicalPath: 'D:\\ws', isTrusted: true })
        }
        if (method === 'lsp.status') {
          return Promise.resolve({
            workspacePath: 'D:\\ws',
            workspaceTrusted: true,
            activeLanguages: ['typescript'],
          })
        }
        if (method === 'editor.openFile') {
          const file = diskFiles.get(params.path)
          const buildRes = () => ({
            path: params.path,
            relativePath: params.path.replace('D:\\ws\\', '').replace(/\\/g, '/'),
            content: file.content,
            encoding: file.encoding,
            hasBom: file.hasBom,
            eol: file.eol,
            mixedEolNormalized: false,
            etag: file.etag,
            sizeBytes: file.content.length,
            lastModifiedUtc: '2026-12-05T00:00:00Z',
            language: file.language,
          })
          if (delayNextOpen) {
            delayNextOpen = false
            return new Promise((resolve) => {
              delayedFirstOpenResolve = resolve
            })
          }
          return Promise.resolve(buildRes())
        }
        if (method === 'editor.saveFile') {
          const file = diskFiles.get(params.path)
          if (params.expectedEtag && params.expectedEtag !== file.etag) {
            const err = new Error('FILE_CONFLICT')
            err.code = 'FILE_CONFLICT'
            return Promise.reject(err)
          }
          const nextEtag = 'etag-2'
          file.content = params.content
          file.etag = nextEtag
          return Promise.resolve({
            path: params.path,
            relativePath: 'src/index.ts',
            etag: nextEtag,
            sizeBytes: params.content.length,
            lastModifiedUtc: '2026-12-05T00:01:00Z',
            encoding: file.encoding,
            hasBom: file.hasBom,
            eol: file.eol,
            saved: true,
          })
        }
        if (method === 'editor.stat') {
          return Promise.resolve({
            items: (params.paths ?? []).map((p) => {
              const file = diskFiles.get(p)
              return file
                ? { path: p, exists: true, etag: file.etag, sizeBytes: file.content.length, lastModifiedUtc: '2026-12-05T00:01:00Z' }
                : { path: p, exists: false }
            }),
          })
        }
        if (method === 'fs.readFile') {
          return Promise.resolve({
            path: params.path,
            relativePath: 'report.docx',
            content: '# Report\n\nOffice markdown',
            encoding: 'office-markdown',
            startLine: 1,
            endLine: 3,
            totalLines: 3,
            truncated: false,
            language: 'markdown',
          })
        }
        if (method === 'editor.getDiffPreview') {
          return Promise.resolve({
            path: params.path,
            snapshotId: params.snapshotId || 'snap-1',
            originalContent: 'const a = 1\n',
            currentContent: 'const a = 2 // user edit\n',
            unifiedDiff: '@@ -1 +1 @@\n-const a = 1\n+const a = 2 // user edit',
            containsUserEdits: true,
            binary: false,
            encodingName: 'utf-8',
          })
        }
        return Promise.resolve({})
      },
      callShort(method, params) {
        return this.call(method, params)
      },
    },
    showToast(msg) {
      toasts.push(msg)
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-ws-stub://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-ws-stub://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-ws-stub://rpc' }
      if (specifier === '@/utils/asyncGuard') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/asyncGuard.ts')).href, context)
      }
      if (specifier === '@/utils/fsEntries') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/fsEntries.ts')).href, context)
      }
      if (specifier === './app' || specifier === './chat') {
        return { shortCircuit: true, url: `wf-ws-stub://${specifier.slice(2)}` }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-ws-stub://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-ws-stub://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-ws-stub://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'export const rpc = { on: (e, h) => globalThis.__wfWsTestStub.rpc.on(e, h), call: (m, p) => globalThis.__wfWsTestStub.rpc.call(m, p), callShort: (m, p) => globalThis.__wfWsTestStub.rpc.callShort(m, p) };',
        }
      }
      if (url === 'wf-ws-stub://app') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'const s = { rightPanelCollapsed: true, showToast: (m) => globalThis.__wfWsTestStub.showToast(m) }; export const useAppStore = () => s;',
        }
      }
      if (url === 'wf-ws-stub://chat') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const useChatStore = () => ({ bindActiveSessionWorkspace: () => {} });',
        }
      }
      return nextLoad(url, context)
    },
  })

  try {
    const { useWorkspaceStore } = await import(pathToFileURL(resolve(uiSrcDir, 'stores/workspace.ts')).href)
    const store = useWorkspaceStore()
    await store.loadWorkspaces()

    // 1. Open code file via editor.openFile & Office file via fs.readFile; lsp.didOpen called ONLY for code/markdown
    await store.openFileTab({ name: 'index.ts', path: 'D:\\ws\\src\\index.ts', relativePath: 'src/index.ts' })
    const tab = store.openTabs.value[0]
    assert.equal(tab.tabKind, 'code')
    assert.equal(tab.etag, 'etag-1')
    assert.equal(tab.lastSavedEtag, 'etag-1')
    assert.equal(tab.isDirty, false)
    assert.equal(tab.activeLsp, true)

    const didOpenCallsAfterCode = rpcCalls.filter((c) => c.method === 'lsp.didOpen')
    assert.equal(didOpenCallsAfterCode.length, 1)
    assert.deepEqual(didOpenCallsAfterCode[0].params, {
      path: 'D:\\ws\\src\\index.ts',
      languageId: 'typescript',
      text: 'export const v = 1\n',
      version: 1,
    })
    assert.equal('grantToken' in didOpenCallsAfterCode[0].params, false)

    await store.openFileTab({ name: 'report.docx', path: 'D:\\ws\\report.docx', relativePath: 'report.docx' })
    assert.equal(store.openTabs.value[1].tabKind, 'office')
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, 1, 'Office tab must NOT trigger lsp.didOpen')

    // 2. Edit + user_save updates lastSavedEtag and clears isDirty; lsp.didChange uses exact contract fields
    store.updateTabContent(tab.id, 'export const v = 2\n')
    assert.equal(tab.isDirty, true)
    assert.equal(tab.version, 2)
    const didChangeCall = rpcCalls.find((c) => c.method === 'lsp.didChange')
    assert.ok(didChangeCall)
    assert.deepEqual(didChangeCall.params, {
      path: 'D:\\ws\\src\\index.ts',
      text: 'export const v = 2\n',
      version: 2,
      languageId: 'typescript',
    })
    assert.equal('grantToken' in didChangeCall.params, false)

    // Diagnostics event (backend LspDiagnosticsResult payload with workspace-relative path and NO workspacePath)
    for (const h of listeners.get('lsp.diagnostics') ?? []) {
      h({
        path: 'src/index.ts',
        freshness: 'fresh',
        bufferDirty: false,
        resultId: null,
        diagnostics: [
          {
            startLine: 1,
            startCharacter: 14,
            endLine: 1,
            endCharacter: 15,
            severity: 1,
            message: 'Type error',
          },
        ],
        summary: { errorCount: 1, warningCount: 0, informationCount: 0, hintCount: 0 },
        source: 'lsp_push',
      })
    }
    assert.equal(tab.diagnostics.length, 1)
    assert.equal(tab.diagnostics[0].startCharacter, 14)
    assert.equal(tab.diagnostics[0].severity, 1)

    const saved = await store.saveTab(tab.id)
    assert.equal(saved, true)
    assert.equal(tab.isDirty, false)
    assert.equal(tab.etag, 'etag-2')
    assert.equal(tab.lastSavedEtag, 'etag-2')
    const saveCall = rpcCalls.find((c) => c.method === 'editor.saveFile')
    assert.equal(saveCall.params.expectedEtag, 'etag-1')
    assert.equal(saveCall.params.source, 'user_save')

    // 3. Self-echo suppression: fs.changed matching lastSavedEtag must NOT call editor.openFile again
    const openCountBeforeEcho = rpcCalls.filter((c) => c.method === 'editor.openFile').length
    await store.handleFsChanged({
      workspacePath: 'D:\\ws',
      changedPaths: ['D:\\ws\\src\\index.ts'],
      kind: 'change',
    })
    const openCountAfterEcho = rpcCalls.filter((c) => c.method === 'editor.openFile').length
    assert.equal(openCountAfterEcho, openCountBeforeEcho, 'Self-echo must NOT reload file')

    // 4. Negative counter-example: dirty tab + external ETag change sets hasConflict=true without overwriting content
    store.updateTabContent(tab.id, 'export const v = "user-unsaved-edit"\n')
    assert.equal(tab.isDirty, true)
    diskFiles.get('D:\\ws\\src\\index.ts').etag = 'etag-3'
    diskFiles.get('D:\\ws\\src\\index.ts').content = 'export const v = "disk-external"\n'

    await store.handleFsChanged({
      workspacePath: 'D:\\ws',
      changedPaths: ['src/index.ts'],
      kind: 'change',
    })
    assert.equal(tab.hasConflict, true)
    assert.equal(tab.conflictDiskEtag, 'etag-3')
    assert.equal(tab.content, 'export const v = "user-unsaved-edit"\n', 'Dirty content must NEVER be overwritten')
    assert.equal(rpcCalls.filter((c) => c.method === 'editor.openFile').length, openCountAfterEcho)

    // 5. Clean tab auto-reloads when disk ETag changes
    await store.openFileTab({ name: 'other.ts', path: 'D:\\ws\\src\\other.ts', relativePath: 'src/other.ts' })
    const otherTab = store.openTabs.value.find((t) => t.path === 'D:\\ws\\src\\other.ts')
    assert.equal(otherTab.isDirty, false)
    diskFiles.get('D:\\ws\\src\\other.ts').etag = 'etag-other-2'
    diskFiles.get('D:\\ws\\src\\other.ts').content = 'export const other = false\n'

    await store.handleFsChanged({
      workspacePath: 'D:\\ws',
      changedPaths: ['D:\\ws\\src\\other.ts'],
      kind: 'change',
    })
    assert.equal(otherTab.content, 'export const other = false\n')
    assert.equal(otherTab.etag, 'etag-other-2')

    // 6. Overflow reconciliation triggers tree refresh and full editor.stat across ALL open file tabs
    const statCountBeforeOverflow = rpcCalls.filter((c) => c.method === 'editor.stat').length
    const listDirBeforeOverflow = rpcCalls.filter((c) => c.method === 'fs.listDir').length
    await store.handleFsChanged({
      workspacePath: 'D:\\ws',
      changedPaths: [],
      kind: 'overflow',
    })
    const statCalls = rpcCalls.filter((c) => c.method === 'editor.stat')
    assert.equal(statCalls.length, statCountBeforeOverflow + 1)
    assert.ok(rpcCalls.filter((c) => c.method === 'fs.listDir').length > listDirBeforeOverflow)
    const overflowPaths = statCalls[statCalls.length - 1].params.paths
    assert.ok(overflowPaths.includes('D:\\ws\\src\\index.ts'))
    assert.ok(overflowPaths.includes('D:\\ws\\src\\other.ts'))
    assert.ok(overflowPaths.includes('D:\\ws\\report.docx'))

    // 7. KeyedTaskRunner race guard: stale out-of-order reload must NOT overwrite newer reload
    delayNextOpen = true
    const staleReload = store.reloadFileTab(otherTab, { preserveContentOnReload: true })
    diskFiles.get('D:\\ws\\src\\other.ts').content = 'export const fresh = 999\n'
    diskFiles.get('D:\\ws\\src\\other.ts').etag = 'etag-other-fresh'
    await store.reloadFileTab(otherTab, { preserveContentOnReload: true })
    assert.equal(otherTab.content, 'export const fresh = 999\n')

    delayedFirstOpenResolve({
      path: 'D:\\ws\\src\\other.ts',
      relativePath: 'src/other.ts',
      content: 'export const stale = 000\n',
      encoding: 'utf-8',
      hasBom: false,
      eol: '\n',
      mixedEolNormalized: false,
      etag: 'etag-other-stale',
      sizeBytes: 24,
      lastModifiedUtc: '2026-12-05T00:00:00Z',
      language: 'typescript',
    })
    await staleReload
    assert.equal(otherTab.content, 'export const fresh = 999\n', 'Stale reload must be discarded')
    assert.equal(otherTab.etag, 'etag-other-fresh')

    // 8. Diff preview tab preserves containsUserEdits warning metadata
    const diffTab = await store.openDiffPreviewTab('D:\\ws\\src\\index.ts', 'snap-99')
    assert.equal(diffTab.tabKind, 'diff')
    assert.equal(diffTab.diffPreview.containsUserEdits, true)
    assert.equal(diffTab.diffPreview.snapshotId, 'snap-99')

    // 9. closeTab emits lsp.didClose ONLY when closing code/markdown tab with no remaining duplicate path tab
    store.closeTab(diffTab.id)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didClose').length, 0, 'Closing diff tab must NOT emit lsp.didClose')
    store.closeTab('D:\\ws\\report.docx')
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didClose').length, 0, 'Closing office tab must NOT emit lsp.didClose')

    store.closeTab(tab.id)
    const didCloseCalls = rpcCalls.filter((c) => c.method === 'lsp.didClose')
    assert.equal(didCloseCalls.length, 1)
    assert.deepEqual(didCloseCalls[0].params, { path: 'D:\\ws\\src\\index.ts' })

    store.dispose()
  } finally {
    hooks.deregister()
    delete globalThis.__wfWsTestStub
  }
})

test('P1-2 LSP sync lifecycle: lazy LSP status refresh, disk reload emits didChange (never duplicate didOpen), grantToken/office isolation, and workspace switch guard', async () => {
  const listeners = new Map()
  const rpcCalls = []
  const toasts = []

  let activeWorkspaceId = 'ws-1'
  let lspActiveLanguagesByWs = {
    'ws-1': [],
    'ws-2': [],
  }
  let rejectNextDidOpen = false
  let delayWs1LspStatusResolve = null
  let delayNextWs1LspStatus = false

  const diskFiles = new Map([
    [
      'D:\\ws1\\src\\a.ts',
      {
        content: 'export const a = 1\n',
        etag: 'a-etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
    [
      'D:\\ws1\\src\\b.ts',
      {
        content: 'export const b = 1\n',
        etag: 'b-etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
    [
      'D:\\ws1\\src\\rejected.ts',
      {
        content: 'export const rejected = 1\n',
        etag: 'rej-etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
    [
      'C:\\external\\readonly.ts',
      {
        content: 'export const secret = 42\n',
        etag: 'ext-etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
    [
      'D:\\ws2\\src\\c.ts',
      {
        content: 'export const c = 1\n',
        etag: 'c-etag-1',
        encoding: 'utf-8',
        hasBom: false,
        eol: '\n',
        language: 'typescript',
      },
    ],
  ])

  globalThis.__wfWsTestStub = {
    rpc: {
      on(event, handler) {
        if (!listeners.has(event)) listeners.set(event, new Set())
        listeners.get(event).add(handler)
        return () => listeners.get(event)?.delete(handler)
      },
      call(method, params) {
        rpcCalls.push({ method, params })
        if (method === 'fs.listWorkspaces') {
          return Promise.resolve({
            workspaces: [
              { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
              { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' },
            ],
            activeWorkspaceId,
          })
        }
        if (method === 'fs.switchWorkspace') {
          activeWorkspaceId = params.workspaceId
          return Promise.resolve(
            params.workspaceId === 'ws-2'
              ? { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' }
              : { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
          )
        }
        if (method === 'fs.listDir') {
          return Promise.resolve({ entries: [] })
        }
        if (method === 'workspace.getTrustStatus') {
          return Promise.resolve({
            workspacePath: params.workspacePath,
            canonicalPath: params.workspacePath,
            isTrusted: true,
          })
        }
        if (method === 'lsp.status') {
          const wsId = params.workspacePath === 'D:\\ws2' ? 'ws-2' : 'ws-1'
          if (wsId === 'ws-1' && delayNextWs1LspStatus) {
            delayNextWs1LspStatus = false
            return new Promise((resolve) => {
              delayWs1LspStatusResolve = resolve
            })
          }
          return Promise.resolve({
            workspacePath: params.workspacePath,
            workspaceTrusted: true,
            activeLanguages: [...lspActiveLanguagesByWs[wsId]],
          })
        }
        if (method === 'lsp.didOpen') {
          if (rejectNextDidOpen) {
            rejectNextDidOpen = false
            return Promise.resolve({
              accepted: false,
              documentOwner: 'Editor',
              version: params.version,
              diagnosticsPending: false,
            })
          }
          // Simulate backend lazy-starting TypeScript LSP on first didOpen
          if (params.languageId === 'typescript' && !lspActiveLanguagesByWs[activeWorkspaceId].includes('typescript')) {
            lspActiveLanguagesByWs[activeWorkspaceId] = ['typescript']
          }
          return Promise.resolve({
            accepted: true,
            documentOwner: 'Editor',
            version: params.version,
            diagnosticsPending: true,
          })
        }
        if (method === 'lsp.didChange') {
          return Promise.resolve({
            accepted: true,
            documentOwner: 'Editor',
            version: params.version,
            diagnosticsPending: true,
          })
        }
        if (method === 'lsp.didClose') {
          return Promise.resolve({ closed: true, documentOwner: 'None' })
        }
        if (method === 'editor.openFile') {
          const file = diskFiles.get(params.path)
          return Promise.resolve({
            path: params.path,
            relativePath: params.path,
            content: file.content,
            encoding: file.encoding,
            hasBom: file.hasBom,
            eol: file.eol,
            mixedEolNormalized: false,
            etag: file.etag,
            sizeBytes: file.content.length,
            lastModifiedUtc: '2026-12-05T00:00:00Z',
            language: file.language,
          })
        }
        if (method === 'editor.stat') {
          return Promise.resolve({
            items: (params.paths ?? []).map((p) => {
              const file = diskFiles.get(p)
              return file
                ? { path: p, exists: true, etag: file.etag, sizeBytes: file.content.length, lastModifiedUtc: '2026-12-05T00:01:00Z' }
                : { path: p, exists: false }
            }),
          })
        }
        if (method === 'fs.readFile') {
          return Promise.resolve({
            path: params.path,
            relativePath: 'report.docx',
            content: '# Report',
            encoding: 'office-markdown',
            startLine: 1,
            endLine: 1,
            totalLines: 1,
            truncated: false,
            language: 'markdown',
          })
        }
        return Promise.resolve({})
      },
      callShort(method, params) {
        return this.call(method, params)
      },
    },
    showToast(msg) {
      toasts.push(msg)
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-ws-stub://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-ws-stub://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-ws-stub://rpc' }
      if (specifier === '@/utils/asyncGuard') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/asyncGuard.ts')).href, context)
      }
      if (specifier === '@/utils/fsEntries') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/fsEntries.ts')).href, context)
      }
      if (specifier === './app' || specifier === './chat') {
        return { shortCircuit: true, url: `wf-ws-stub://${specifier.slice(2)}` }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-ws-stub://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-ws-stub://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-ws-stub://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'export const rpc = { on: (e, h) => globalThis.__wfWsTestStub.rpc.on(e, h), call: (m, p) => globalThis.__wfWsTestStub.rpc.call(m, p), callShort: (m, p) => globalThis.__wfWsTestStub.rpc.callShort(m, p) };',
        }
      }
      if (url === 'wf-ws-stub://app') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'const s = { rightPanelCollapsed: true, showToast: (m) => globalThis.__wfWsTestStub.showToast(m) }; export const useAppStore = () => s;',
        }
      }
      if (url === 'wf-ws-stub://chat') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const useChatStore = () => ({ bindActiveSessionWorkspace: () => {} });',
        }
      }
      return nextLoad(url, context)
    },
  })

  try {
    const { useWorkspaceStore } = await import(pathToFileURL(resolve(uiSrcDir, 'stores/workspace.ts')).href + '?p12=1')
    const store = useWorkspaceStore()
    await store.loadWorkspaces()
    // Let initial fire-and-forget refreshWorkspaceMetadata settle (returns activeLanguages: [])
    await Promise.resolve()
    assert.deepEqual(store.activeLspLanguages.value, [])

    // 1. Lazy LSP startup: initial lsp.status=[] -> open a.ts -> lsp.didOpen triggers lsp.status=['typescript'] -> activeLsp flips to true -> updateTabContent sends lsp.didChange
    await store.openFileTab({ name: 'a.ts', path: 'D:\\ws1\\src\\a.ts', relativePath: 'src/a.ts' })
    const tabA = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.ts')
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true, 'tab.activeLsp must flip to true after lazy LSP startup refreshes lsp.status')
    assert.deepEqual(store.activeLspLanguages.value, ['typescript'])
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, 1)

    store.updateTabContent(tabA.id, 'export const a = 2\n')
    assert.equal(tabA.version, 2)
    let didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, 1)
    assert.deepEqual(didChangeCalls[0].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const a = 2\n',
      version: 2,
      languageId: 'typescript',
    })

    // 2. External fs.changed -> reconcileTabsWithStat reloads clean a.ts -> emits lsp.didChange (NOT duplicate lsp.didOpen!)
    tabA.isDirty = false
    diskFiles.get('D:\\ws1\\src\\a.ts').etag = 'a-etag-2'
    diskFiles.get('D:\\ws1\\src\\a.ts').content = 'export const a = 999 // disk update\n'

    const didOpenCountBeforeReload = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    await store.handleFsChanged({
      workspacePath: 'D:\\ws1',
      changedPaths: ['D:\\ws1\\src\\a.ts'],
      kind: 'change',
    })

    assert.equal(
      rpcCalls.filter((c) => c.method === 'lsp.didOpen').length,
      didOpenCountBeforeReload,
      'Reloading an already-opened tab MUST NOT re-send lsp.didOpen',
    )
    didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, 2)
    assert.deepEqual(didChangeCalls[1].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const a = 999 // disk update\n',
      version: 3,
      languageId: 'typescript',
    })

    // Manual reloadTabFromDisk also emits lsp.didChange without lsp.didOpen
    diskFiles.get('D:\\ws1\\src\\a.ts').etag = 'a-etag-3'
    diskFiles.get('D:\\ws1\\src\\a.ts').content = 'export const a = 1000\n'
    await store.reloadTabFromDisk(tabA.id)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, didOpenCountBeforeReload)
    didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, 3)
    assert.equal(didChangeCalls[2].params.version, 4)
    assert.equal(didChangeCalls[2].params.text, 'export const a = 1000\n')

    // 3. Negative counter-examples: office tab (even when 'markdown' LSP is active) & grantToken external read-only tab NEVER trigger lsp.didOpen or lsp.didChange
    lspActiveLanguagesByWs['ws-1'] = ['typescript', 'markdown']
    await store.refreshLspStatus('D:\\ws1')
    assert.deepEqual(store.activeLspLanguages.value, ['typescript', 'markdown'])

    const didOpenBeforeNeg = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    const didChangeBeforeNeg = rpcCalls.filter((c) => c.method === 'lsp.didChange').length
    const didCloseBeforeNeg = rpcCalls.filter((c) => c.method === 'lsp.didClose').length

    await store.openFileTab({ name: 'report.docx', path: 'D:\\ws1\\report.docx', relativePath: 'report.docx' })
    const officeTab = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\report.docx')
    assert.equal(officeTab.tabKind, 'office')
    assert.equal(officeTab.language, 'markdown')
    assert.equal(officeTab.activeLsp, false, 'office tab must keep activeLsp=false even when markdown LSP is active')
    assert.equal(officeTab.lspOpened, false, 'office tab must keep lspOpened=false')
    await store.reloadTabFromDisk(officeTab.id)
    assert.equal(officeTab.activeLsp, false, 'office tab reload must keep activeLsp=false')
    assert.equal(officeTab.lspOpened, false, 'office tab reload must keep lspOpened=false')
    store.closeTab(officeTab.id)

    await store.openFileTab(
      { name: 'readonly.ts', path: 'C:\\external\\readonly.ts', relativePath: 'readonly.ts' },
      { grantToken: 'grant-ext-1' },
    )
    const extTab = store.openTabs.value.find((t) => t.path === 'C:\\external\\readonly.ts')
    assert.equal(extTab.activeLsp, false, 'grantToken tab must keep activeLsp=false even when TS LSP is active')
    assert.equal(extTab.lspOpened, false)
    diskFiles.get('C:\\external\\readonly.ts').etag = 'ext-etag-2'
    diskFiles.get('C:\\external\\readonly.ts').content = 'export const secret = 43\n'
    await store.reconcileTabsWithStat([extTab])
    store.updateTabContent(extTab.id, 'export const secret = 44\n')
    store.closeTab(extTab.id)

    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, didOpenBeforeNeg)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, didChangeBeforeNeg)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didClose').length, didCloseBeforeNeg)

    // 4. Negative counter-example: rejected lsp.didOpen (accepted: false) when TS LSP is active leaves lspOpened=false; updateTabContent & closeTab must NOT emit lsp.didChange or lsp.didClose
    rejectNextDidOpen = true
    await store.openFileTab({ name: 'rejected.ts', path: 'D:\\ws1\\src\\rejected.ts', relativePath: 'src/rejected.ts' })
    const tabRejected = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\rejected.ts')
    assert.equal(tabRejected.activeLsp, true)
    assert.equal(tabRejected.lspOpened, false)
    store.updateTabContent(tabRejected.id, 'export const rejected = 2\n')
    assert.equal(
      rpcCalls.filter((c) => c.method === 'lsp.didChange').length,
      didChangeBeforeNeg,
      'updateTabContent must NOT emit lsp.didChange when lsp.didOpen was rejected (lspOpened=false)',
    )
    store.closeTab(tabRejected.id)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didClose').length, didCloseBeforeNeg)

    // 5. Negative counter-example: stale lsp.status after switchWorkspace must NOT overwrite new workspace's activeLspLanguages or tab.activeLsp
    delayNextWs1LspStatus = true
    const ws1ReloadPromise = store.openFileTab({ name: 'b.ts', path: 'D:\\ws1\\src\\b.ts', relativePath: 'src/b.ts' })
    // Yield microtasks until delayed ws-1 lsp.status is in flight
    for (let i = 0; i < 10 && !delayWs1LspStatusResolve; i += 1) {
      await Promise.resolve()
    }
    assert.ok(delayWs1LspStatusResolve, 'ws-1 lsp.status must be in flight before switchWorkspace')

    await store.switchWorkspace('ws-2')
    assert.deepEqual(store.activeLspLanguages.value, [])
    assert.equal(tabA.lspOpened, false, 'workspace switch must reset lspOpened on prior workspace tabs')
    assert.equal(tabA.activeLsp, false, 'workspace switch must reset activeLsp on prior workspace tabs')

    // Now resolve stale ws-1 lsp.status with ['typescript']
    delayWs1LspStatusResolve({
      workspacePath: 'D:\\ws1',
      workspaceTrusted: true,
      activeLanguages: ['typescript'],
    })
    await ws1ReloadPromise
    assert.deepEqual(store.activeLspLanguages.value, [], 'Stale ws-1 lsp.status must NOT pollute ws-2')
    assert.equal(tabA.activeLsp, false)

    store.dispose()
  } finally {
    hooks.deregister()
    delete globalThis.__wfWsTestStub
  }
})

test('Main workbench integration contracts: RightPanel, ChatWorkspace, and App.vue satisfy T8-04 invariants', () => {
  const rightPanel = readFileSync(resolve(uiSrcDir, 'components/RightPanel.vue'), 'utf8')
  const chatWorkspace = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf8')
  const appVue = readFileSync(resolve(uiSrcDir, 'App.vue'), 'utf8')
  const chatStoreSrc = readFileSync(resolve(uiSrcDir, 'stores/chat.ts'), 'utf8')
  const typesTs = readFileSync(resolve(uiSrcDir, 'bridge/types.ts'), 'utf8')

  // RightPanel.vue: lazy Monaco + hasActiveBackendLsp + containsUserEdits warning + conflict bar + dirty dot + startCharacter
  assert.match(rightPanel, /defineAsyncComponent\(\(\) => import\(['"]\.\/MonacoCodeEditor\.vue['"]\)\)/)
  assert.match(rightPanel, /defineAsyncComponent\(\(\) => import\(['"]\.\/MonacoDiffEditor\.vue['"]\)\)/)
  assert.match(rightPanel, /:has-active-backend-lsp=/)
  assert.match(rightPanel, /containsUserEdits/)
  assert.match(rightPanel, /含用户修改（逐块撤回前请确认，避免误删手动改动）/)
  assert.match(rightPanel, /tab\.hasConflict/)
  assert.match(rightPanel, /reloadTabFromDisk\(workspaceStore\.activeFileTab\.id,\s*\{\s*discardDirty:\s*true\s*\}\)/)
  assert.match(rightPanel, /tab\.isDirty/)
  assert.match(rightPanel, /d\.startCharacter/)
  assert.match(rightPanel, /d\.endCharacter/)

  // types.ts: Lsp* contracts strictly aligned with WorkspaceDtos.cs (startCharacter/endCharacter/workspaceTrusted, no startColumn/endColumn/isTrusted)
  assert.match(typesTs, /export interface LspWorkspaceStatusDto\s*\{[^}]*workspaceTrusted:\s*boolean/s)
  assert.match(typesTs, /export interface LspDiagnosticItemDto\s*\{[^}]*startCharacter:\s*number[^}]*severity:\s*number/s)
  assert.match(typesTs, /export interface LspHoverResult\s*\{[^}]*found:\s*boolean[^}]*markdown:\s*string[^}]*bufferDirty:\s*boolean/s)
  assert.match(typesTs, /export interface LspLocationsResult\s*\{[^}]*locations:\s*LspLocationItemDto\[\][^}]*bufferDirty:\s*boolean/s)
  assert.match(typesTs, /export interface LspSymbolsResult\s*\{[^}]*symbols:\s*LspSymbolItemDto\[\]/s)
  assert.match(typesTs, /export type LspDiagnosticsUpdatedPayload\s*=\s*LspDiagnosticsResult/)
  assert.doesNotMatch(typesTs, /\bstartColumn\b|\bendColumn\b/)

  // ChatWorkspace.vue: streaming markdown + document dragover/drop preventDefault + grantToken + Zone D reminder
  assert.match(chatWorkspace, /renderStreamingMarkdown/)
  assert.match(chatWorkspace, /finalizeStreamBlocks/)
  assert.match(chatWorkspace, /document\.addEventListener\(['"]dragover['"]/)
  assert.match(chatWorkspace, /document\.addEventListener\(['"]drop['"]/)
  assert.match(chatWorkspace, /document\.removeEventListener\(['"]dragover['"]/)
  assert.match(chatWorkspace, /document\.removeEventListener\(['"]drop['"]/)
  assert.match(chatWorkspace, /grantToken/)
  assert.match(chatWorkspace, /pendingContextReminders/)
  assert.match(chatStoreSrc, /<context_reminder>/)

  // App.vue: bubbling useContextKeyHotkeys + editorFocused sync + main-only app.heartbeat
  assert.match(appVue, /useContextKeyHotkeys/)
  assert.doesNotMatch(appVue, /window\.addEventListener\(['"]keydown['"],\s*handleGlobalKeyDown,\s*true\)/)
  assert.match(appVue, /setContextKey\(['"]editorFocused['"]/)
  assert.match(appVue, /!isQuickAskWindow\(\)/)
  assert.match(appVue, /rpc\.call\(['"]app\.heartbeat['"]/)
})

async function createForensicWorkspaceHarness(tag, { onCall }) {
  const listeners = new Map()
  const rpcCalls = []
  const toasts = []

  globalThis.__wfWsTestStub = {
    rpc: {
      on(event, handler) {
        if (!listeners.has(event)) listeners.set(event, new Set())
        listeners.get(event).add(handler)
        return () => listeners.get(event)?.delete(handler)
      },
      call(method, params) {
        rpcCalls.push({ method, params })
        return onCall(method, params, listeners)
      },
      callShort(method, params) {
        return this.call(method, params)
      },
    },
    showToast(msg) {
      toasts.push(msg)
    },
  }

  const hooks = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (specifier === 'pinia') return { shortCircuit: true, url: 'wf-ws-stub://pinia' }
      if (specifier === 'vue') return { shortCircuit: true, url: 'wf-ws-stub://vue' }
      if (specifier === '@/bridge/rpc') return { shortCircuit: true, url: 'wf-ws-stub://rpc' }
      if (specifier === '@/utils/asyncGuard') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/asyncGuard.ts')).href, context)
      }
      if (specifier === '@/utils/fsEntries') {
        return nextResolve(pathToFileURL(resolve(uiSrcDir, 'utils/fsEntries.ts')).href, context)
      }
      if (specifier === './app' || specifier === './chat') {
        return { shortCircuit: true, url: `wf-ws-stub://${specifier.slice(2)}` }
      }
      return nextResolve(specifier, context)
    },
    load(url, context, nextLoad) {
      if (url === 'wf-ws-stub://pinia') {
        return { shortCircuit: true, format: 'module', source: 'export const defineStore = (_id, setup) => () => setup()' }
      }
      if (url === 'wf-ws-stub://vue') {
        return {
          shortCircuit: true,
          format: 'module',
          source: 'export const ref = (v) => ({ value: v }); export const computed = (fn) => ({ get value() { return fn() } });',
        }
      }
      if (url === 'wf-ws-stub://rpc') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'export const rpc = { on: (e, h) => globalThis.__wfWsTestStub.rpc.on(e, h), call: (m, p) => globalThis.__wfWsTestStub.rpc.call(m, p), callShort: (m, p) => globalThis.__wfWsTestStub.rpc.callShort(m, p) };',
        }
      }
      if (url === 'wf-ws-stub://app') {
        return {
          shortCircuit: true,
          format: 'module',
          source:
            'const s = { rightPanelCollapsed: true, showToast: (m) => globalThis.__wfWsTestStub.showToast(m) }; export const useAppStore = () => s;',
        }
      }
      if (url === 'wf-ws-stub://chat') {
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
    pathToFileURL(resolve(uiSrcDir, 'stores/workspace.ts')).href + `?forensic_r2=${tag}`
  )
  const store = useWorkspaceStore()

  return {
    store,
    listeners,
    rpcCalls,
    toasts,
    emit(event, payload) {
      for (const h of listeners.get(event) ?? []) {
        h(payload)
      }
    },
    cleanup() {
      store.dispose()
      hooks.deregister()
      delete globalThis.__wfWsTestStub
    },
  }
}

test('Forensic R2 [P1-2a] negative counter-example: closeTab during in-flight lsp.didOpen compensates with lsp.didClose so reopen succeeds', async () => {
  const backendOpenedDocs = new Set()
  let delayNextDidOpen = true
  let pendingDidOpenResolve = null

  const harness = await createForensicWorkspaceHarness('p1_2a_close_inflight', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted: true })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', workspaceTrusted: true, activeLanguages: ['typescript'] })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: 'export const a = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'a-etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        if (backendOpenedDocs.has(params.path)) {
          return Promise.reject(new Error('Duplicate Editor open rejected'))
        }
        if (delayNextDidOpen) {
          delayNextDidOpen = false
          return new Promise((resolve) => {
            pendingDidOpenResolve = (res) => {
              if (res.accepted !== false) {
                backendOpenedDocs.add(params.path)
              }
              resolve(res)
            }
          })
        }
        backendOpenedDocs.add(params.path)
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didClose') {
        backendOpenedDocs.delete(params.path)
        return Promise.resolve({ closed: true, documentOwner: 'None' })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()

    const firstOpenPromise = store.openFileTab({
      name: 'a.ts',
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
    })

    for (let i = 0; i < 20 && !pendingDidOpenResolve; i += 1) {
      await Promise.resolve()
    }
    assert.ok(pendingDidOpenResolve, 'lsp.didOpen must be in-flight before closeTab')

    const tab1 = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.ts')
    assert.equal(tab1.lspOpening, true)
    assert.equal(tab1.lspOpened, false)

    // Close tab BEFORE lsp.didOpen settles -> closeTab must NOT prematurely emit didClose
    store.closeTab(tab1.id)
    assert.equal(store.openTabs.value.length, 0)
    assert.equal(
      rpcCalls.filter((c) => c.method === 'lsp.didClose').length,
      0,
      'closeTab must not send lsp.didClose while didOpen is still in flight',
    )

    // Now delayed didOpen returns accepted: true -> store must compensate with 1 lsp.didClose
    pendingDidOpenResolve({
      accepted: true,
      documentOwner: 'Editor',
      version: 1,
      diagnosticsPending: true,
    })
    await firstOpenPromise

    const didCloseCalls = rpcCalls.filter((c) => c.method === 'lsp.didClose')
    assert.equal(didCloseCalls.length, 1, 'In-flight didOpen completion for closed tab must send compensating lsp.didClose')
    assert.deepEqual(didCloseCalls[0].params, { path: 'D:\\ws1\\src\\a.ts' })
    assert.equal(backendOpenedDocs.has('D:\\ws1\\src\\a.ts'), false)

    // Reopening the same file must succeed with a fresh lsp.didOpen (no "Duplicate Editor open rejected")
    await store.openFileTab({
      name: 'a.ts',
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
    })
    const reopenedTab = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.ts')
    assert.equal(reopenedTab.lspOpened, true)
    assert.equal(reopenedTab.lspOpening, false)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, 2)
    assert.equal(backendOpenedDocs.has('D:\\ws1\\src\\a.ts'), true)
  } finally {
    harness.cleanup()
  }
})

test('Forensic R2 [P1-2b] negative counter-example: concurrent reloadFileTab during in-flight lsp.didOpen deduplicates didOpen and ends with lspOpened=true & activeLsp=true', async () => {
  let delayNextDidOpen = true
  let pendingDidOpenResolve = null
  let activeLanguages = []
  let diskContent = 'export const a = 1\n'
  let diskEtag = 'a-etag-1'

  const harness = await createForensicWorkspaceHarness('p1_2b_dedup_didopen', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted: true })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', workspaceTrusted: true, activeLanguages: [...activeLanguages] })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: diskContent,
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: diskEtag,
          sizeBytes: diskContent.length,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        if (delayNextDidOpen) {
          delayNextDidOpen = false
          return new Promise((resolve) => {
            pendingDidOpenResolve = (res) => {
              activeLanguages = ['typescript']
              resolve(res)
            }
          })
        }
        activeLanguages = ['typescript']
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()

    const openPromise = store.openFileTab({
      name: 'a.ts',
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
    })

    for (let i = 0; i < 20 && !pendingDidOpenResolve; i += 1) {
      await Promise.resolve()
    }
    assert.ok(pendingDidOpenResolve, 'first lsp.didOpen must be pending')
    const tab = store.openTabs.value[0]
    assert.equal(tab.lspOpening, true)

    // Trigger concurrent reloadFileTab #2 while lsp.didOpen #1 is still pending
    diskContent = 'export const a = 2 // reloaded concurrently\n'
    diskEtag = 'a-etag-2'
    const reloadPromise = store.reloadFileTab(tab, { preserveContentOnReload: true })

    // Give reloadFileTab #2 time to finish editor.openFile and reach syncTabWithLsp
    for (let i = 0; i < 10; i += 1) {
      await Promise.resolve()
    }
    assert.equal(
      rpcCalls.filter((c) => c.method === 'lsp.didOpen').length,
      1,
      'Concurrent reloadFileTab must NOT issue a duplicate second lsp.didOpen',
    )

    pendingDidOpenResolve({
      accepted: true,
      documentOwner: 'Editor',
      version: 1,
      diagnosticsPending: true,
    })

    await Promise.all([openPromise, reloadPromise])

    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, 1, 'Total lsp.didOpen must stay 1')
    assert.equal(tab.lspOpened, true)
    assert.equal(tab.lspOpening, false)
    assert.equal(tab.activeLsp, true)
    assert.equal(tab.content, 'export const a = 2 // reloaded concurrently\n')
    const didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, 1)
    assert.equal(didChangeCalls[0].params.text, 'export const a = 2 // reloaded concurrently\n')
    assert.equal(didChangeCalls[0].params.version, 2)
  } finally {
    harness.cleanup()
  }
})

test('Forensic R2 [P1-2c] negative counter-example: in-flight lsp.didOpen flushes buffered edits via lsp.didChange, and in-flight reloadFileTab preserves dirty user edits with conflict', async () => {
  let delayNextDidOpen = true
  let pendingDidOpenResolve = null
  let delayNextOpenFile = false
  let pendingOpenFileResolve = null
  let activeLanguages = []

  const harness = await createForensicWorkspaceHarness('p1_2c_flush_and_dirty_guard', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted: true })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', workspaceTrusted: true, activeLanguages: [...activeLanguages] })
      }
      if (method === 'editor.openFile') {
        if (delayNextOpenFile) {
          delayNextOpenFile = false
          return new Promise((resolve) => {
            pendingOpenFileResolve = resolve
          })
        }
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: 'export const v = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        if (delayNextDidOpen) {
          delayNextDidOpen = false
          return new Promise((resolve) => {
            pendingDidOpenResolve = (res) => {
              activeLanguages = ['typescript']
              resolve(res)
            }
          })
        }
        activeLanguages = ['typescript']
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()

    // Part 1: user edits while lsp.didOpen is pending -> must flush lsp.didChange after didOpen resolves
    const openPromise = store.openFileTab({
      name: 'a.ts',
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
    })
    for (let i = 0; i < 20 && !pendingDidOpenResolve; i += 1) {
      await Promise.resolve()
    }
    assert.ok(pendingDidOpenResolve)

    const tab = store.openTabs.value[0]
    store.updateTabContent(tab.id, 'export const v = 2 // edited during didOpen\n')
    assert.equal(tab.version, 2)
    assert.equal(tab.isDirty, true)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, 0)

    pendingDidOpenResolve({
      accepted: true,
      documentOwner: 'Editor',
      version: 1,
      diagnosticsPending: true,
    })
    await openPromise

    assert.equal(tab.lspOpened, true)
    assert.equal(tab.activeLsp, true)
    const didChangeAfterOpen = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeAfterOpen.length, 1, 'In-flight edits during didOpen must be flushed via lsp.didChange')
    assert.deepEqual(didChangeAfterOpen[0].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const v = 2 // edited during didOpen\n',
      version: 2,
      languageId: 'typescript',
    })

    // Part 2: user edits while reloadFileTab (editor.openFile) is pending -> must NOT overwrite dirty content
    tab.isDirty = false
    tab.hasConflict = false
    delayNextOpenFile = true
    const reloadPromise = store.reloadFileTab(tab, { preserveContentOnReload: true })

    for (let i = 0; i < 20 && !pendingOpenFileResolve; i += 1) {
      await Promise.resolve()
    }
    assert.ok(pendingOpenFileResolve, 'editor.openFile must be pending before user edit')

    store.updateTabContent(tab.id, 'export const v = 3 // user edit while reading disk\n')
    assert.equal(tab.isDirty, true)

    pendingOpenFileResolve({
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
      content: 'export const v = 999 // disk content\n',
      encoding: 'utf-8',
      hasBom: false,
      eol: '\n',
      mixedEolNormalized: false,
      etag: 'etag-2',
      sizeBytes: 37,
      lastModifiedUtc: '2026-12-05T00:01:00Z',
      language: 'typescript',
    })
    await reloadPromise

    assert.equal(
      tab.content,
      'export const v = 3 // user edit while reading disk\n',
      'Disk read completion must NEVER overwrite user edits made while reloadFileTab was in flight',
    )
    assert.equal(tab.isDirty, true)
    assert.equal(tab.hasConflict, true)
    assert.equal(tab.conflictDiskEtag, 'etag-2')
  } finally {
    harness.cleanup()
  }
})

test('Forensic R2 [P1-1] negative counter-example: workspace.trustChanged(isTrusted=false) resets LSP state while preserving edits, and trustActiveWorkspace(true) re-opens LSP', async () => {
  let isTrusted = true
  let activeLanguages = []

  const harness = await createForensicWorkspaceHarness('p1_1_trust_changed', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted })
      }
      if (method === 'workspace.trust') {
        isTrusted = Boolean(params.trusted)
        if (!isTrusted) activeLanguages = []
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({
          workspacePath: 'D:\\ws1',
          workspaceTrusted: isTrusted,
          activeLanguages: isTrusted ? [...activeLanguages] : [],
        })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: 'export const a = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        if (!isTrusted) {
          return Promise.resolve({
            accepted: false,
            documentOwner: 'Editor',
            version: params.version,
            diagnosticsPending: false,
          })
        }
        if (!activeLanguages.includes('typescript')) {
          activeLanguages = ['typescript']
        }
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls, emit } = harness
    await store.loadWorkspaces()

    await store.openFileTab({
      name: 'a.ts',
      path: 'D:\\ws1\\src\\a.ts',
      relativePath: 'src/a.ts',
    })
    const tabA = store.openTabs.value[0]
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)
    assert.deepEqual(store.activeLspLanguages.value, ['typescript'])

    // User has unsaved edit before trust is revoked
    store.updateTabContent(tabA.id, 'export const a = 77 // unsaved edit\n')
    assert.equal(tabA.isDirty, true)

    // Broadcast workspace.trustChanged(isTrusted: false)
    isTrusted = false
    activeLanguages = []
    emit('workspace.trustChanged', {
      workspacePath: 'D:\\ws1',
      canonicalPath: 'D:\\ws1',
      isTrusted: false,
      reason: 'revoked',
    })

    assert.equal(tabA.lspOpened, false, 'workspace.trustChanged(false) must reset tab.lspOpened')
    assert.equal(tabA.activeLsp, false, 'workspace.trustChanged(false) must reset tab.activeLsp')
    assert.equal(tabA.lspOpening, false, 'workspace.trustChanged(false) must reset tab.lspOpening')
    assert.deepEqual(store.activeLspLanguages.value, [], 'workspace.trustChanged(false) must clear activeLspLanguages')
    assert.equal(store.workspaceTrust.value.isTrusted, false)
    assert.equal(tabA.content, 'export const a = 77 // unsaved edit\n', 'Unsaved edits must be preserved')
    assert.equal(tabA.isDirty, true)

    // Re-trust workspace -> must re-open TS tab in LSP
    const didOpenBeforeRetrust = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    const trustRes = await store.trustActiveWorkspace(true)
    assert.equal(trustRes.isTrusted, true)

    const didOpenAfterRetrust = rpcCalls.filter((c) => c.method === 'lsp.didOpen')
    assert.equal(didOpenAfterRetrust.length, didOpenBeforeRetrust + 1, 'trustActiveWorkspace(true) must re-trigger lsp.didOpen')
    assert.equal(didOpenAfterRetrust[didOpenAfterRetrust.length - 1].params.text, 'export const a = 77 // unsaved edit\n')
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)
    assert.deepEqual(store.activeLspLanguages.value, ['typescript'])
  } finally {
    harness.cleanup()
  }
})

test('Forensic R3 [P1-1a] untrusted open + edit returns accepted=false, then trustChanged(true) & trustActiveWorkspace(true) re-open LSP with unsaved edits and resume didChange', async () => {
  const trustByWs = {
    'D:\\ws1': false,
    'D:\\ws2': false,
  }
  const activeLanguagesByWs = {
    'D:\\ws1': [],
    'D:\\ws2': [],
  }
  let activeWsId = 'ws-1'

  const harness = await createForensicWorkspaceHarness('r3_p1_1a_untrusted_then_trust', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [
            { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
            { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' },
          ],
          activeWorkspaceId: activeWsId,
        })
      }
      if (method === 'fs.switchWorkspace') {
        activeWsId = params.workspaceId
        return Promise.resolve(
          params.workspaceId === 'ws-2'
            ? { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' }
            : { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
        )
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        const wsPath = params.workspacePath
        return Promise.resolve({
          workspacePath: wsPath,
          canonicalPath: wsPath,
          isTrusted: Boolean(trustByWs[wsPath]),
        })
      }
      if (method === 'workspace.trust') {
        const wsPath = params.workspacePath
        trustByWs[wsPath] = Boolean(params.trusted)
        if (!trustByWs[wsPath]) activeLanguagesByWs[wsPath] = []
        return Promise.resolve({
          workspacePath: wsPath,
          canonicalPath: wsPath,
          isTrusted: trustByWs[wsPath],
        })
      }
      if (method === 'lsp.status') {
        const wsPath = params.workspacePath
        const trusted = Boolean(trustByWs[wsPath])
        return Promise.resolve({
          workspacePath: wsPath,
          workspaceTrusted: trusted,
          activeLanguages: trusted ? [...(activeLanguagesByWs[wsPath] ?? [])] : [],
        })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: params.path,
          content: 'export const v = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        const wsPath = params.path.startsWith('D:\\ws2') ? 'D:\\ws2' : 'D:\\ws1'
        if (!trustByWs[wsPath]) {
          return Promise.resolve({
            accepted: false,
            documentOwner: 'Editor',
            version: params.version,
            diagnosticsPending: false,
          })
        }
        if (!activeLanguagesByWs[wsPath].includes('typescript')) {
          activeLanguagesByWs[wsPath] = ['typescript']
        }
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls, emit } = harness
    await store.loadWorkspaces()
    assert.equal(store.workspaceTrust.value.isTrusted, false)

    // 1. Open and edit in untrusted ws-1 -> lsp.didOpen returns accepted: false
    await store.openFileTab({ name: 'a.ts', path: 'D:\\ws1\\src\\a.ts', relativePath: 'src/a.ts' })
    const tabA = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.ts')
    assert.equal(tabA.lspOpened, false)
    assert.equal(tabA.activeLsp, false)

    store.updateTabContent(tabA.id, 'export const v = 10 // unsaved before trust\n')
    assert.equal(tabA.isDirty, true)
    assert.equal(tabA.version, 2)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, 0)

    // Negative counter-example: workspace.trustChanged(true) for a DIFFERENT workspace must NOT open ws-1 tab
    const didOpenBeforeUnrelated = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    emit('workspace.trustChanged', {
      workspacePath: 'D:\\unrelated',
      canonicalPath: 'D:\\unrelated',
      isTrusted: true,
      reason: 'unrelated',
    })
    await new Promise((r) => setTimeout(r, 0))
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, didOpenBeforeUnrelated)
    assert.equal(tabA.lspOpened, false)

    // 2. Positive: workspace.trustChanged(isTrusted: true) for active ws-1 auto-opens LSP with latest unsaved edits
    trustByWs['D:\\ws1'] = true
    emit('workspace.trustChanged', {
      workspacePath: 'D:\\ws1',
      canonicalPath: 'D:\\ws1',
      isTrusted: true,
      reason: 'host_approved',
    })
    await new Promise((r) => setTimeout(r, 0))

    const didOpenCalls = rpcCalls.filter((c) => c.method === 'lsp.didOpen')
    assert.equal(didOpenCalls.length, didOpenBeforeUnrelated + 1)
    assert.deepEqual(didOpenCalls[didOpenCalls.length - 1].params, {
      path: 'D:\\ws1\\src\\a.ts',
      languageId: 'typescript',
      text: 'export const v = 10 // unsaved before trust\n',
      version: 2,
    })
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)

    // Subsequent edit emits lsp.didChange normally
    store.updateTabContent(tabA.id, 'export const v = 11\n')
    const didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, 1)
    assert.deepEqual(didChangeCalls[0].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const v = 11\n',
      version: 3,
      languageId: 'typescript',
    })

    // 3. Switch to untrusted ws-2, open & edit file, then call trustActiveWorkspace(true)
    await store.switchWorkspace('ws-2')
    assert.equal(store.workspaceTrust.value.isTrusted, false)
    await store.openFileTab({ name: 'b.ts', path: 'D:\\ws2\\src\\b.ts', relativePath: 'src/b.ts' })
    const tabB = store.openTabs.value.find((t) => t.path === 'D:\\ws2\\src\\b.ts')
    assert.equal(tabB.lspOpened, false)
    assert.equal(tabB.activeLsp, false)

    store.updateTabContent(tabB.id, 'export const b = 99 // unsaved in ws2\n')
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, 1)

    const didOpenBeforeWs2Trust = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    const trustRes = await store.trustActiveWorkspace(true)
    assert.equal(trustRes.isTrusted, true)

    const didOpenAfterWs2Trust = rpcCalls.filter((c) => c.method === 'lsp.didOpen')
    assert.equal(didOpenAfterWs2Trust.length, didOpenBeforeWs2Trust + 1)
    assert.deepEqual(didOpenAfterWs2Trust[didOpenAfterWs2Trust.length - 1].params, {
      path: 'D:\\ws2\\src\\b.ts',
      languageId: 'typescript',
      text: 'export const b = 99 // unsaved in ws2\n',
      version: 2,
    })
    assert.equal(tabB.lspOpened, true)
    assert.equal(tabB.activeLsp, true)

    store.updateTabContent(tabB.id, 'export const b = 100\n')
    const didChangeAfterWs2Trust = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeAfterWs2Trust.length, 2)
    assert.deepEqual(didChangeAfterWs2Trust[1].params, {
      path: 'D:\\ws2\\src\\b.ts',
      text: 'export const b = 100\n',
      version: 3,
      languageId: 'typescript',
    })
  } finally {
    harness.cleanup()
  }
})

test('Forensic R3 [P1-1b] cross-workspace round-trip ws1 -> ws2 -> ws1 resets LSP on leave and automatically re-opens ws1 tabs on return', async () => {
  let activeWsId = 'ws-1'
  const activeLanguagesByWs = {
    'D:\\ws1': [],
    'D:\\ws2': [],
  }

  const harness = await createForensicWorkspaceHarness('r3_p1_1b_cross_ws_roundtrip', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [
            { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
            { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' },
          ],
          activeWorkspaceId: activeWsId,
        })
      }
      if (method === 'fs.switchWorkspace') {
        activeWsId = params.workspaceId
        return Promise.resolve(
          params.workspaceId === 'ws-2'
            ? { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' }
            : { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
        )
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({
          workspacePath: params.workspacePath,
          canonicalPath: params.workspacePath,
          isTrusted: true,
        })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({
          workspacePath: params.workspacePath,
          workspaceTrusted: true,
          activeLanguages: [...(activeLanguagesByWs[params.workspacePath] ?? [])],
        })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: params.path,
          content: params.path.includes('ws2') ? 'export const c = 1\n' : 'export const a = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen') {
        const wsPath = params.path.startsWith('D:\\ws2') ? 'D:\\ws2' : 'D:\\ws1'
        if (!activeLanguagesByWs[wsPath].includes('typescript')) {
          activeLanguagesByWs[wsPath] = ['typescript']
        }
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()

    // 1. Open and edit a.ts in ws1
    await store.openFileTab({ name: 'a.ts', path: 'D:\\ws1\\src\\a.ts', relativePath: 'src/a.ts' })
    const tabA = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.ts')
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)
    store.updateTabContent(tabA.id, 'export const a = 2\n')
    assert.equal(tabA.version, 2)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, 1)

    // 2. Switch ws1 -> ws2: tabA LSP state must reset, and opening ws2 file must NOT keep tabA activeLsp=true
    await store.switchWorkspace('ws-2')
    assert.equal(tabA.lspOpened, false)
    assert.equal(tabA.activeLsp, false)
    assert.equal(tabA.lspOpening, false)
    assert.equal(tabA.content, 'export const a = 2\n')
    assert.equal(tabA.isDirty, true)

    await store.openFileTab({ name: 'c.ts', path: 'D:\\ws2\\src\\c.ts', relativePath: 'src/c.ts' })
    const tabC = store.openTabs.value.find((t) => t.path === 'D:\\ws2\\src\\c.ts')
    assert.equal(tabC.lspOpened, true)
    assert.equal(tabC.activeLsp, true)
    assert.equal(tabA.activeLsp, false, 'ws1 tab must stay activeLsp=false even after ws2 activates typescript LSP')
    assert.equal(tabA.lspOpened, false)

    // Negative counter-example: editing ws1 tab while ws2 is active must NOT send lsp.didChange
    const didChangeBeforeSwitchBack = rpcCalls.filter((c) => c.method === 'lsp.didChange').length
    store.updateTabContent(tabA.id, 'export const a = 2.5\n')
    assert.equal(tabA.version, 3)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, didChangeBeforeSwitchBack)

    // 3. Switch ws2 -> ws1: tabC resets, tabA automatically re-opens in ws1 LSP with latest content
    const didOpenBeforeReturn = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    await store.switchWorkspace('ws-1')

    assert.equal(tabC.lspOpened, false)
    assert.equal(tabC.activeLsp, false)

    const didOpenAfterReturn = rpcCalls.filter((c) => c.method === 'lsp.didOpen')
    assert.equal(didOpenAfterReturn.length, didOpenBeforeReturn + 1)
    assert.deepEqual(didOpenAfterReturn[didOpenAfterReturn.length - 1].params, {
      path: 'D:\\ws1\\src\\a.ts',
      languageId: 'typescript',
      text: 'export const a = 2.5\n',
      version: 3,
    })
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)

    // Subsequent edit on tabA resumes lsp.didChange normally
    store.updateTabContent(tabA.id, 'export const a = 4\n')
    const didChangeAfterReturn = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeAfterReturn.length, didChangeBeforeSwitchBack + 1)
    assert.deepEqual(didChangeAfterReturn[didChangeAfterReturn.length - 1].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const a = 4\n',
      version: 4,
      languageId: 'typescript',
    })
  } finally {
    harness.cleanup()
  }
})

test('Forensic R3 [P2-A] dirty conflict reloadTabFromDisk preserves dirty content by default and overwrites + syncs lsp.didChange when discardDirty=true', async () => {
  let diskContent = 'export const a = 1\n'
  let diskEtag = 'etag-1'

  const harness = await createForensicWorkspaceHarness('r3_p2_a_discard_dirty', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted: true })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({
          workspacePath: 'D:\\ws1',
          workspaceTrusted: true,
          activeLanguages: ['typescript'],
        })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: diskContent,
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: diskEtag,
          sizeBytes: diskContent.length,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'editor.stat') {
        return Promise.resolve({
          items: (params.paths ?? []).map((p) => ({
            path: p,
            exists: true,
            etag: diskEtag,
            sizeBytes: diskContent.length,
            lastModifiedUtc: '2026-12-05T00:01:00Z',
          })),
        })
      }
      if (method === 'lsp.didOpen') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      if (method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()

    await store.openFileTab({ name: 'a.ts', path: 'D:\\ws1\\src\\a.ts', relativePath: 'src/a.ts' })
    const tabA = store.openTabs.value[0]
    assert.equal(tabA.lspOpened, true)
    assert.equal(tabA.activeLsp, true)

    store.updateTabContent(tabA.id, 'export const a = "user-dirty"\n')
    assert.equal(tabA.isDirty, true)
    assert.equal(tabA.version, 2)

    // External disk update triggers conflict
    diskContent = 'export const a = "disk-latest"\n'
    diskEtag = 'etag-2'
    await store.handleFsChanged({
      workspacePath: 'D:\\ws1',
      changedPaths: ['D:\\ws1\\src\\a.ts'],
      kind: 'change',
    })
    assert.equal(tabA.hasConflict, true)
    assert.equal(tabA.conflictDiskEtag, 'etag-2')
    assert.equal(tabA.content, 'export const a = "user-dirty"\n')

    // Negative counter-example: default reloadTabFromDisk(tabId) MUST keep dirty content and conflict state
    const didChangeBeforeDefaultReload = rpcCalls.filter((c) => c.method === 'lsp.didChange').length
    await store.reloadTabFromDisk(tabA.id)
    assert.equal(tabA.content, 'export const a = "user-dirty"\n', 'Default reloadTabFromDisk must preserve dirty edits')
    assert.equal(tabA.isDirty, true)
    assert.equal(tabA.hasConflict, true)
    assert.equal(tabA.conflictDiskEtag, 'etag-2')
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, didChangeBeforeDefaultReload)

    // Positive: explicit { discardDirty: true } (used by conflict banner button) overwrites with disk content and syncs LSP
    const didOpenBeforeDiscard = rpcCalls.filter((c) => c.method === 'lsp.didOpen').length
    await store.reloadTabFromDisk(tabA.id, { discardDirty: true })
    assert.equal(tabA.content, 'export const a = "disk-latest"\n')
    assert.equal(tabA.isDirty, false)
    assert.equal(tabA.hasConflict, false)
    assert.equal(tabA.conflictDiskEtag, null)
    assert.equal(tabA.etag, 'etag-2')
    assert.equal(tabA.lastSavedEtag, 'etag-2')
    assert.equal(tabA.version, 3)
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didOpen').length, didOpenBeforeDiscard, 'Must NOT re-send didOpen')

    const didChangeCalls = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChangeCalls.length, didChangeBeforeDefaultReload + 1)
    assert.deepEqual(didChangeCalls[didChangeCalls.length - 1].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const a = "disk-latest"\n',
      version: 3,
      languageId: 'typescript',
    })
  } finally {
    harness.cleanup()
  }
})

test('[P1-4] updateTabContent continues emitting lsp.didChange after backend LRU eviction flips tab.activeLsp to false', async () => {
  let activeLanguages = ['typescript']
  let isTrusted = true

  const harness = await createForensicWorkspaceHarness('p1_4_lru_eviction_didchange', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [{ id: 'ws-1', path: 'D:\\ws1', name: 'ws1' }],
          activeWorkspaceId: 'ws-1',
        })
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({ workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({
          workspacePath: 'D:\\ws1',
          workspaceTrusted: isTrusted,
          activeLanguages: [...activeLanguages],
        })
      }
      if (method === 'editor.openFile') {
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.ts',
          content: 'export const a = 1\n',
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: 'etag-1',
          sizeBytes: 19,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'typescript',
        })
      }
      if (method === 'lsp.didOpen' || method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: activeLanguages.includes('typescript'),
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls } = harness
    await store.loadWorkspaces()
    await store.openFileTab({ name: 'a.ts', path: 'D:\\ws1\\src\\a.ts', relativePath: 'src/a.ts' })

    const tab = store.openTabs.value[0]
    assert.equal(tab.lspOpened, true)
    assert.equal(tab.activeLsp, true)

    // Simulate backend LRU eviction of typescript language server (workspace still trusted, tab still lspOpened)
    activeLanguages = []
    await store.refreshLspStatus('D:\\ws1')
    assert.equal(tab.activeLsp, false, 'UI activeLsp badge must reflect evicted language server')
    assert.equal(tab.lspOpened, true, 'lspOpened must remain true while editor holds ownership')

    // Positive: editing while tab.activeLsp === false MUST still emit lsp.didChange with latest text & version
    store.updateTabContent(tab.id, 'export const a = 2 // edited after LRU eviction\n')
    const didChanges = rpcCalls.filter((c) => c.method === 'lsp.didChange')
    assert.equal(didChanges.length, 1)
    assert.deepEqual(didChanges[0].params, {
      path: 'D:\\ws1\\src\\a.ts',
      text: 'export const a = 2 // edited after LRU eviction\n',
      version: 2,
      languageId: 'typescript',
    })

    // Negative counter-example: if workspace trust is revoked, updateTabContent must NOT emit lsp.didChange
    isTrusted = false
    store.workspaceTrust.value = { workspacePath: 'D:\\ws1', canonicalPath: 'D:\\ws1', isTrusted: false }
    store.updateTabContent(tab.id, 'export const a = 3 // untrusted\n')
    assert.equal(rpcCalls.filter((c) => c.method === 'lsp.didChange').length, 1)
  } finally {
    harness.cleanup()
  }
})

test('[P2-2] cross-workspace identical relativePath src/a.cs isolates fs.changed and lsp.diagnostics', async () => {
  let activeWsId = 'ws-1'
  const diskByPath = new Map([
    ['D:\\ws1\\src\\a.cs', { content: 'class A { int v = 1; }\n', etag: 'ws1-etag-1' }],
    ['D:\\ws2\\src\\a.cs', { content: 'class A { int v = 2; }\n', etag: 'ws2-etag-1' }],
  ])

  const harness = await createForensicWorkspaceHarness('p2_2_cross_workspace_relpath_isolation', {
    onCall(method, params) {
      if (method === 'fs.listWorkspaces') {
        return Promise.resolve({
          workspaces: [
            { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
            { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' },
          ],
          activeWorkspaceId: activeWsId,
        })
      }
      if (method === 'fs.switchWorkspace') {
        activeWsId = params.workspaceId
        return Promise.resolve(
          params.workspaceId === 'ws-2'
            ? { id: 'ws-2', path: 'D:\\ws2', name: 'ws2' }
            : { id: 'ws-1', path: 'D:\\ws1', name: 'ws1' },
        )
      }
      if (method === 'fs.listDir') return Promise.resolve({ entries: [] })
      if (method === 'workspace.getTrustStatus') {
        return Promise.resolve({
          workspacePath: params.workspacePath,
          canonicalPath: params.workspacePath,
          isTrusted: true,
        })
      }
      if (method === 'lsp.status') {
        return Promise.resolve({
          workspacePath: params.workspacePath,
          workspaceTrusted: true,
          activeLanguages: ['csharp'],
        })
      }
      if (method === 'editor.openFile') {
        const entry = diskByPath.get(params.path)
        return Promise.resolve({
          path: params.path,
          relativePath: 'src/a.cs',
          content: entry.content,
          encoding: 'utf-8',
          hasBom: false,
          eol: '\n',
          mixedEolNormalized: false,
          etag: entry.etag,
          sizeBytes: entry.content.length,
          lastModifiedUtc: '2026-12-05T00:00:00Z',
          language: 'csharp',
        })
      }
      if (method === 'editor.stat') {
        return Promise.resolve({
          items: (params.paths ?? []).map((p) => {
            const entry = diskByPath.get(p)
            return entry
              ? { path: p, exists: true, etag: entry.etag, sizeBytes: entry.content.length, lastModifiedUtc: '2026-12-05T00:01:00Z' }
              : { path: p, exists: false }
          }),
        })
      }
      if (method === 'lsp.didOpen' || method === 'lsp.didChange') {
        return Promise.resolve({
          accepted: true,
          documentOwner: 'Editor',
          version: params.version,
          diagnosticsPending: true,
        })
      }
      return Promise.resolve({})
    },
  })

  try {
    const { store, rpcCalls, emit } = harness
    await store.loadWorkspaces()

    // Open src/a.cs in ws-1, then switch to ws-2 and open src/a.cs in ws-2
    await store.openFileTab({ name: 'a.cs', path: 'D:\\ws1\\src\\a.cs', relativePath: 'src/a.cs' })
    const tabWs1 = store.openTabs.value.find((t) => t.path === 'D:\\ws1\\src\\a.cs')
    assert.ok(tabWs1)

    await store.switchWorkspace('ws-2')
    await store.openFileTab({ name: 'a.cs', path: 'D:\\ws2\\src\\a.cs', relativePath: 'src/a.cs' })
    const tabWs2 = store.openTabs.value.find((t) => t.path === 'D:\\ws2\\src\\a.cs')
    assert.ok(tabWs2)

    // 1. Negative counter-example: fs.changed from ws-2 with relative path 'src/a.cs' must ONLY stat/reload ws-2 tab, NEVER ws-1 tab
    diskByPath.set('D:\\ws1\\src\\a.cs', { content: 'class A { int v = 999; }\n', etag: 'ws1-etag-changed' })
    diskByPath.set('D:\\ws2\\src\\a.cs', { content: 'class A { int v = 22; }\n', etag: 'ws2-etag-2' })
    const statCountBefore = rpcCalls.filter((c) => c.method === 'editor.stat').length
    await store.handleFsChanged({
      workspacePath: 'D:\\ws2',
      changedPaths: ['src/a.cs'],
      kind: 'change',
    })
    const statCalls = rpcCalls.filter((c) => c.method === 'editor.stat').slice(statCountBefore)
    assert.equal(statCalls.length, 1)
    assert.deepEqual(statCalls[0].params.paths, ['D:\\ws2\\src\\a.cs'])
    assert.equal(tabWs2.content, 'class A { int v = 22; }\n')
    assert.equal(tabWs1.content, 'class A { int v = 1; }\n')

    // 2. Negative counter-example: lsp.diagnostics WITHOUT workspacePath while ws-2 is active must NOT touch ws-1 tab
    emit('lsp.diagnostics', {
      path: 'src/a.cs',
      freshness: 'fresh',
      bufferDirty: false,
      resultId: null,
      diagnostics: [{ startLine: 1, startCharacter: 1, endLine: 1, endCharacter: 5, severity: 1, message: 'ws2-err-no-ws' }],
      summary: { errorCount: 1, warningCount: 0, informationCount: 0, hintCount: 0 },
      source: 'lsp_push',
    })
    assert.equal(tabWs2.diagnostics.length, 1)
    assert.equal(tabWs2.diagnostics[0].message, 'ws2-err-no-ws')
    assert.equal(tabWs1.diagnostics.length, 0, 'ws-1 tab must not receive ws-2 diagnostics without workspacePath')

    // 3. Negative counter-example: lsp.diagnostics WITH workspacePath='D:\\ws1' while ws-2 is active must be ignored
    emit('lsp.diagnostics', {
      path: 'src/a.cs',
      workspacePath: 'D:\\ws1',
      freshness: 'fresh',
      bufferDirty: false,
      resultId: null,
      diagnostics: [{ startLine: 1, startCharacter: 1, endLine: 1, endCharacter: 5, severity: 1, message: 'stale-ws1-err' }],
      summary: { errorCount: 1, warningCount: 0, informationCount: 0, hintCount: 0 },
      source: 'lsp_push',
    })
    assert.equal(tabWs1.diagnostics.length, 0)
    assert.equal(tabWs2.diagnostics[0].message, 'ws2-err-no-ws')

    // 4. Positive: lsp.diagnostics WITH workspacePath='D:\\ws2' while ws-2 is active updates ws-2 tab only
    emit('lsp.diagnostics', {
      path: 'src/a.cs',
      workspacePath: 'D:\\ws2',
      freshness: 'fresh',
      bufferDirty: false,
      resultId: null,
      diagnostics: [{ startLine: 1, startCharacter: 1, endLine: 1, endCharacter: 5, severity: 2, message: 'ws2-warn-with-ws' }],
      summary: { errorCount: 0, warningCount: 1, informationCount: 0, hintCount: 0 },
      source: 'lsp_push',
    })
    assert.equal(tabWs2.diagnostics.length, 1)
    assert.equal(tabWs2.diagnostics[0].message, 'ws2-warn-with-ws')
    assert.equal(tabWs1.diagnostics.length, 0)
  } finally {
    harness.cleanup()
  }
})

test('inferLanguage highlights MiniProgram/Web/Config files (wxml/wxss/vue/Dockerfile)', async () => {
  const { inferLanguage } = await import('../src/stores/workspace.ts')
  assert.equal(inferLanguage('pages/index/index.wxml'), 'html')
  assert.equal(inferLanguage('pages/index/index.wxss'), 'css')
  assert.equal(inferLanguage('utils/format.wxs'), 'javascript')
  assert.equal(inferLanguage('src/App.vue'), 'html')
  assert.equal(inferLanguage('Dockerfile'), 'dockerfile')
  assert.equal(inferLanguage('.env.production'), 'ini')
  assert.equal(inferLanguage('Cargo.toml'), 'ini')
  assert.equal(inferLanguage('README.unknownext'), 'plaintext')
})
