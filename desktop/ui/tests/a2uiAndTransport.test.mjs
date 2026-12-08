import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import {
  DevFallbackTransport,
  WKWebViewTransport,
  WebView2Transport,
  detectHostTransport,
} from '../src/bridge/transport.ts'
import {
  RpcBridgeClient,
  callWithAdditionalObjects,
  onHostEvent,
  rpcCall,
} from '../src/bridge/rpc.ts'
import {
  A2uiEvalError,
  MAX_A2UI_EXPR_DEPTH,
  MAX_A2UI_TREE_DEPTH,
  evaluateA2uiExpression,
  evaluateA2uiValue,
  isSafeA2uiImageUrl,
  parseAndValidateA2uiSurface,
} from '../src/utils/a2ui/index.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))
const uiSrcDir = resolve(__dirname, '../src')

test('transport.ts detects WebView2, WKWebView, and DevFallback transports', () => {
  const originalWindow = globalThis.window
  try {
    delete globalThis.window
    assert.equal(detectHostTransport().kind, 'dev-fallback')
    assert.ok(detectHostTransport() instanceof DevFallbackTransport)

    globalThis.window = {
      webkit: {
        messageHandlers: {
          workfunny: {
            postMessage() {},
          },
        },
      },
    }
    const wk = detectHostTransport()
    assert.equal(wk.kind, 'wkwebview')
    assert.equal(wk.isNativeHost, true)
    assert.ok(wk instanceof WKWebViewTransport)

    globalThis.window = {
      chrome: {
        webview: {
          postMessage() {},
        },
      },
    }
    const wv2 = detectHostTransport()
    assert.equal(wv2.kind, 'webview2')
    assert.equal(wv2.isNativeHost, true)
    assert.ok(wv2 instanceof WebView2Transport)
  } finally {
    if (originalWindow === undefined) {
      delete globalThis.window
    } else {
      globalThis.window = originalWindow
    }
  }
})

test('RpcBridgeClient dispatches over WKWebViewTransport and custom HostTransport, and preserves rpc.ts exports', async () => {
  const originalWindow = globalThis.window
  const posted = []

  globalThis.window = {
    webkit: {
      messageHandlers: {
        workfunny: {
          postMessage(msg) {
            posted.push(msg)
            // Simulate Swift WKWebView host response via __workfunnyReceiveHostMessage
            queueMicrotask(() => {
              globalThis.window.__workfunnyReceiveHostMessage({
                type: 'res',
                id: msg.id,
                ok: true,
                data: { pong: true, method: msg.method },
              })
            })
          },
        },
      },
    },
  }

  try {
    const client = new RpcBridgeClient()
    assert.equal(client.isWebView, true)
    assert.equal(client.transportKind, 'wkwebview')

    const res = await client.call('app.heartbeat', { windowKind: 'main' })
    assert.deepEqual(res, { pong: true, method: 'app.heartbeat' })
    assert.equal(posted.length, 1)
    assert.equal(posted[0].method, 'app.heartbeat')

    // Event dispatch via WKWebView receiver
    let evtPayload = null
    const off = client.on('billing.updated', (p) => {
      evtPayload = p
    })
    globalThis.window.__workfunnyReceiveHostMessage({
      type: 'evt',
      event: 'billing.updated',
      payload: { creditsBalance: 888 },
    })
    assert.deepEqual(evtPayload, { creditsBalance: 888 })
    off()
    client.destroy()
  } finally {
    if (originalWindow === undefined) {
      delete globalThis.window
    } else {
      globalThis.window = originalWindow
    }
  }

  // Verify rpc.ts compatibility helper exports exist and work in devFallback
  assert.equal(typeof rpcCall, 'function')
  assert.equal(typeof callWithAdditionalObjects, 'function')
  assert.equal(typeof onHostEvent, 'function')
  const hb = await rpcCall('app.heartbeat', { windowKind: 'main' })
  assert.equal(hb.ok, true)
})

test('A2UI evaluator allows pure allowlist functions up to depth 5 and safe data paths', () => {
  assert.equal(MAX_A2UI_EXPR_DEPTH, 5)
  const data = { user: { name: 'alice', score: 0.875 }, items: ['a', 'b', 'c'] }

  // Depth 5 nested expression (must succeed)
  const expr5 = 'upper(trim(concat(user.name, "-", formatNumber(mul(user.score, 100), 1))))'
  // Nesting: upper(1) -> trim(2) -> concat(3) -> formatNumber(4) -> mul(5)
  const out = evaluateA2uiExpression(expr5, data)
  assert.equal(out, 'ALICE-87.5')

  const templated = evaluateA2uiValue('Hi {{ upper(user.name) }} ({{ count(items) }})', data)
  assert.equal(templated, 'Hi ALICE (3)')

  const structured = evaluateA2uiValue(
    { call: 'formatCurrency', args: [{ call: 'add', args: [10, { path: 'user.score' }] }, '$'] },
    data,
  )
  assert.equal(structured, '$10.88')
})

test('A2UI evaluator rejects depth > 5, eval/unknown functions, and prototype access', () => {
  const data = { a: 'x' }

  // Depth 6 string expression -> rejected
  assert.throws(
    () => evaluateA2uiExpression('upper(lower(trim(upper(lower(trim(a))))))', data),
    (err) => err instanceof A2uiEvalError && err.code === 'EXPR_MAX_DEPTH_EXCEEDED',
  )

  // Depth 6 structured call -> rejected
  const deepCall = {
    call: 'upper',
    args: [
      {
        call: 'lower',
        args: [
          {
            call: 'trim',
            args: [
              {
                call: 'upper',
                args: [
                  {
                    call: 'lower',
                    args: [{ call: 'trim', args: ['hi'] }],
                  },
                ],
              },
            ],
          },
        ],
      },
    ],
  }
  assert.throws(
    () => evaluateA2uiValue(deepCall, data),
    (err) => err instanceof A2uiEvalError && err.code === 'EXPR_MAX_DEPTH_EXCEEDED',
  )

  // Forbidden eval / Function / unknown functions
  assert.throws(
    () => evaluateA2uiExpression('eval("1+1")', data),
    (err) => err instanceof A2uiEvalError && err.code === 'FORBIDDEN_IDENTIFIER',
  )
  assert.throws(
    () => evaluateA2uiExpression('Function("return 1")()', data),
    (err) => err instanceof A2uiEvalError && err.code === 'FORBIDDEN_IDENTIFIER',
  )
  assert.throws(
    () => evaluateA2uiExpression('unknownEvilFn(a)', data),
    (err) => err instanceof A2uiEvalError && err.code === 'UNKNOWN_FUNCTION',
  )

  // Prototype access attempts
  for (const protoExpr of ['__proto__', 'a.__proto__', 'a.constructor.prototype', 'constructor']) {
    assert.throws(
      () => evaluateA2uiExpression(protoExpr, data),
      (err) =>
        err instanceof A2uiEvalError &&
        (err.code === 'FORBIDDEN_IDENTIFIER' || err.code === 'FORBIDDEN_PROPERTY_ACCESS'),
    )
  }
})

test('A2UI validator accepts valid surface up to depth 12, handles Strict vs Lenient, and enforces safe media', () => {
  assert.equal(MAX_A2UI_TREE_DEPTH, 12)

  // Build exact depth-12 tree (must succeed)
  const components12 = {}
  for (let i = 1; i <= 11; i++) {
    components12[`n${i}`] = { id: `n${i}`, type: 'Box', children: [`n${i + 1}`] }
  }
  components12.n12 = { id: 'n12', type: 'Text', text: 'Leaf at depth 12' }

  const valid12 = parseAndValidateA2uiSurface({
    version: '1.0',
    surfaceId: 'surf-12',
    rootId: 'n1',
    components: components12,
  })
  assert.equal(valid12.ok, true)
  assert.equal(valid12.surface?.surfaceId, 'surf-12')

  // Safe raster data URI and local asset path allowed
  assert.equal(isSafeA2uiImageUrl('data:image/png;base64,iVBORw0KGgo='), true)
  assert.equal(isSafeA2uiImageUrl('/assets/preview.webp'), true)

  // Lenient mode downgrades unknown component to Fallback with warning
  const lenientRes = parseAndValidateA2uiSurface(
    {
      surfaceId: 'surf-lenient',
      rootId: 'r',
      components: {
        r: { id: 'r', type: 'Column', children: ['u'] },
        u: { id: 'u', type: 'CustomWidget', text: 'fallback text' },
      },
    },
    { mode: 'Lenient' },
  )
  assert.equal(lenientRes.ok, true)
  assert.equal(lenientRes.surface?.root.children[0].type, 'Fallback')
  assert.equal(lenientRes.surface?.warnings.length, 1)
})

test('A2UI validator rejects depth > 12, cyclic graph, unsafe media, and unknown components in Strict mode', () => {
  // 1. Depth 13 rejected
  const components13 = {}
  for (let i = 1; i <= 12; i++) {
    components13[`n${i}`] = { id: `n${i}`, type: 'Box', children: [`n${i + 1}`] }
  }
  components13.n13 = { id: 'n13', type: 'Text', text: 'Too deep' }

  const depthRes = parseAndValidateA2uiSurface({
    surfaceId: 'surf-13',
    rootId: 'n1',
    components: components13,
  })
  assert.equal(depthRes.ok, false)
  assert.ok(depthRes.errors.some((e) => e.code === 'A2UI_MAX_DEPTH_EXCEEDED'))

  // 2. Cyclic component graph rejected without stack overflow
  const cycleRes = parseAndValidateA2uiSurface({
    surfaceId: 'surf-cycle',
    rootId: 'a',
    components: {
      a: { id: 'a', type: 'Column', children: ['b'] },
      b: { id: 'b', type: 'Row', children: ['a'] },
    },
  })
  assert.equal(cycleRes.ok, false)
  assert.ok(cycleRes.errors.some((e) => e.code === 'A2UI_CYCLE_DETECTED'))

  // 3. Unsafe media URLs rejected (svg+xml & remote https)
  assert.equal(isSafeA2uiImageUrl('data:image/svg+xml;base64,PHN2Zz4='), false)
  assert.equal(isSafeA2uiImageUrl('https://evil.com/x.png'), false)
  assert.equal(isSafeA2uiImageUrl('http://evil.com/x.png'), false)

  for (const badSrc of ['data:image/svg+xml;base64,PHN2Zz4=', 'https://evil.com/x.png']) {
    const mediaRes = parseAndValidateA2uiSurface({
      surfaceId: 'surf-media',
      rootId: 'img1',
      components: {
        img1: { id: 'img1', type: 'Image', props: { src: badSrc } },
      },
    })
    assert.equal(mediaRes.ok, false)
    assert.ok(mediaRes.errors.some((e) => e.code === 'A2UI_UNSAFE_MEDIA_URL'))
  }

  // 4. Strict mode rejects unknown component types
  const strictRes = parseAndValidateA2uiSurface(
    {
      surfaceId: 'surf-strict',
      rootId: 'r',
      components: {
        r: { id: 'r', type: 'UnknownApprovalSpoof', text: 'Approve' },
      },
    },
    { mode: 'Strict' },
  )
  assert.equal(strictRes.ok, false)
  assert.ok(strictRes.errors.some((e) => e.code === 'A2UI_UNKNOWN_COMPONENT'))
})

test('A2uiSurface.vue and ChatWorkspace.vue enforce AI 生成 frame', () => {
  const a2uiVue = readFileSync(resolve(uiSrcDir, 'components/A2uiSurface.vue'), 'utf-8')
  assert.match(a2uiVue, /AI 生成/)
  assert.match(a2uiVue, /data-a2ui-surface="true"/)
  assert.match(a2uiVue, /MAX_A2UI_TREE_DEPTH/)

  const chatVue = readFileSync(resolve(uiSrcDir, 'components/ChatWorkspace.vue'), 'utf-8')
  assert.match(chatVue, /import A2uiSurface from '\.\/A2uiSurface\.vue'/)
  assert.match(chatVue, /<A2uiSurface/)
})

test('A2UI validator unwraps backend A2uiToolHandler { ok, aiGeneratedBadge, surface } envelope', () => {
  const res = parseAndValidateA2uiSurface({
    ok: true,
    aiGeneratedBadge: 'AI 生成',
    surface: {
      surfaceId: 'ppt-outline-1',
      root: 'root-card',
      components: [
        { id: 'root-card', type: 'Card', children: ['title-1'] },
        { id: 'title-1', type: 'Heading', props: { text: '季度汇报大纲' } },
      ],
      data: {},
      mode: 'Strict',
    },
    warnings: [],
  })
  assert.equal(res.ok, true)
  assert.equal(res.surface?.surfaceId, 'ppt-outline-1')
  assert.equal(res.surface?.root.id, 'root-card')
  assert.equal(res.surface?.root.children[0]?.text, '季度汇报大纲')
})
