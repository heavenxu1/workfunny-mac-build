import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { JSDOM } from 'jsdom'
import {
  highlightCodeLines,
  isSafeHref,
  isSafeInlineImageDataUri,
  renderMarkdown,
  sanitizeCodeHtml,
  sanitizeMarkdownHtml,
} from '../src/utils/markdown.ts'

const __dirname = dirname(fileURLToPath(import.meta.url))

function assertNoActiveDomElementsOrEvents(html, contextLabel) {
  const doc = new JSDOM(`<body>${html}</body>`).window.document
  const forbidden = doc.querySelectorAll('script, svg, animate, iframe, object, embed, form, style, noscript')
  assert.equal(forbidden.length, 0, `${contextLabel}: forbidden DOM elements found: ${html}`)

  for (const el of doc.querySelectorAll('*')) {
    for (const attr of el.attributes) {
      assert.ok(!attr.name.toLowerCase().startsWith('on'), `${contextLabel}: unexpected event attr ${attr.name} in ${html}`)
    }
  }
  return doc
}

test('Counter-example 1: malicious .docx / Markdown <img onerror> payloads are completely neutralized', () => {
  const payloads = [
    '<img src=x onerror=alert(1)>',
    '<img src="x" onerror="fetch(\'https://evil.test\')">',
    '正文前\n\n| 列 |\n| --- |\n| <img src=x onerror=alert(1)> |',
    '# 标题\n\n<IMG SRC=x ONERROR=alert(1)>',
  ]

  for (const payload of payloads) {
    const mdOut = renderMarkdown(payload)
    assert.ok(!/<img\b/i.test(mdOut), `renderMarkdown must not emit <img> for: ${payload}`)
    const mdDoc = assertNoActiveDomElementsOrEvents(mdOut, 'renderMarkdown')
    assert.equal(mdDoc.querySelectorAll('img').length, 0)

    const htmlOut = sanitizeMarkdownHtml(payload)
    assert.ok(!/<img\b/i.test(htmlOut), `sanitizeMarkdownHtml must remove unsafe <img> for: ${payload}`)
    assert.ok(!/\bonerror\b/i.test(htmlOut), `sanitizeMarkdownHtml must strip onerror for: ${payload}`)
    const htmlDoc = assertNoActiveDomElementsOrEvents(htmlOut, 'sanitizeMarkdownHtml')
    assert.equal(htmlDoc.querySelectorAll('img').length, 0)
  }
})

test('Counter-example 2: <svg><animate onbegin=...>, <svg onload=...>, <script>, <iframe>, <form> are stripped', () => {
  const dangerousVectors = [
    '<svg><animate onbegin=alert(1) /></svg>',
    '<svg onload=alert(1)>',
    '<script>alert(1)</script>',
    '<iframe src="https://evil.test"></iframe>',
    '<object data="https://evil.test/x.swf"></object>',
    '<embed src="https://evil.test/x.swf">',
    '<form action="https://evil.test"><input type="password" name="pw"></form>',
    '<style>body { background: url(https://evil.test/leak); }</style>',
    '<noscript><img src=x onerror=alert(1)></noscript>',
  ]

  for (const vector of dangerousVectors) {
    const mdOut = renderMarkdown(vector)
    assert.ok(!/<(?:svg|animate|script|iframe|object|embed|form|style|noscript|input)\b/i.test(mdOut), `renderMarkdown must not contain active tag for: ${vector}`)
    assertNoActiveDomElementsOrEvents(mdOut, 'renderMarkdown')

    const htmlOut = sanitizeMarkdownHtml(vector)
    assert.ok(!/<(?:svg|animate|script|iframe|object|embed|form|style|noscript|input)\b/i.test(htmlOut), `sanitizeMarkdownHtml must strip tag for: ${vector}`)
    assert.ok(!/\bon(?:begin|load|error|click)\b/i.test(htmlOut), `sanitizeMarkdownHtml must strip event handlers for: ${vector}`)
    assertNoActiveDomElementsOrEvents(htmlOut, 'sanitizeMarkdownHtml')
  }
})

test('Counter-example 3: obfuscated javascript:, java\\tscript:, vbscript:, data: links produce NO dangerous href', () => {
  const mdLinks = [
    '[click](java\tscript:alert(1))',
    '[click](<java\tscript:alert(1)>)',
    '[click](java&#x09;script:alert(1))',
    '[click](javascript:alert(1))',
    '[click](vbscript:msgbox(1))',
    '[click](data:text/html,<script>alert(1)</script>)',
    '<a href="java&#x09;script:alert(1)">x</a>',
    '<a href="javascript:alert(1)">x</a>',
  ]

  for (const payload of mdLinks) {
    const mdOut = renderMarkdown(payload)
    assert.ok(!/<a\b[^>]*\bhref\s*=/i.test(mdOut), `renderMarkdown must not emit <a href> for: ${payload}, got: ${mdOut}`)
    const doc = assertNoActiveDomElementsOrEvents(mdOut, 'renderMarkdown link')
    assert.equal(doc.querySelectorAll('a[href]').length, 0)
  }

  const rawLinks = [
    '<a href="java&#x09;script:alert(1)">x</a>',
    '<a href="java\tscript:alert(1)">x</a>',
    '<a href="javascript:alert(1)">x</a>',
    '<a href="vbscript:msgbox(1)">x</a>',
    '<a href="data:text/html,<script>alert(1)</script>">x</a>',
    '<a href="//evil.test/phish">x</a>',
  ]

  for (const raw of rawLinks) {
    const htmlOut = sanitizeMarkdownHtml(raw)
    assert.ok(!/\bhref\s*=/i.test(htmlOut), `sanitizeMarkdownHtml must strip dangerous href for: ${raw}, got: ${htmlOut}`)
    assert.ok(htmlOut.includes('>x</a>'), `link label text should remain safely: ${htmlOut}`)
    const doc = assertNoActiveDomElementsOrEvents(htmlOut, 'sanitizeMarkdownHtml link')
    assert.equal(doc.querySelectorAll('a[href]').length, 0)
  }

  assert.equal(isSafeHref('java\tscript:alert(1)'), false)
  assert.equal(isSafeHref('java&#x09;script:alert(1)'), false)
  assert.equal(isSafeHref('javascript:alert(1)'), false)
  assert.equal(isSafeHref('vbscript:msgbox(1)'), false)
  assert.equal(isSafeHref('data:text/html,<script>alert(1)</script>'), false)
  assert.equal(isSafeHref('//evil.test/leak'), false)
})

test('Counter-example 4: remote tracking <img> and data:image/svg+xml are blocked', () => {
  const mdImages = [
    '![](https://evil.test/leak.png)',
    '![track](http://evil.test/leak.png)',
    '![proto](//evil.test/leak.png)',
    '<img src="https://evil.test/leak.png">',
    '<img src="//evil.test/leak.png">',
    '![](data:image/svg+xml;base64,PHN2Zz4=)',
    '<img src="data:image/svg+xml;base64,PHN2Zz4=">',
  ]

  for (const payload of mdImages) {
    const mdOut = renderMarkdown(payload)
    assert.ok(!/<img\b/i.test(mdOut), `renderMarkdown must NOT emit <img> for: ${payload}, got: ${mdOut}`)
  }

  const rawImages = [
    '<img src="https://evil.test/leak.png" alt="track">',
    '<img src="http://evil.test/leak.png" alt="track">',
    '<img src="//evil.test/leak.png" alt="track">',
    '<img src="data:image/svg+xml;base64,PHN2Zz4=" alt="svg">',
    '<img src="data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==" alt="html">',
  ]

  for (const raw of rawImages) {
    const htmlOut = sanitizeMarkdownHtml(raw)
    assert.ok(!/<img\b/i.test(htmlOut), `sanitizeMarkdownHtml must remove remote/svg <img> for: ${raw}, got: ${htmlOut}`)
  }

  assert.equal(isSafeInlineImageDataUri('https://evil.test/leak.png'), false)
  assert.equal(isSafeInlineImageDataUri('data:image/svg+xml;base64,PHN2Zz4='), false)
})

test('highlightCodeLines and sanitizeCodeHtml escape/strip unsafe HTML while keeping hljs spans', () => {
  const plainLines = highlightCodeLines('line1\n<img src=x onerror=alert(1)>', 'plaintext')
  assert.equal(plainLines.length, 2)
  assert.equal(plainLines[0], 'line1')
  assert.ok(!/<img\b/i.test(plainLines[1]))
  assert.ok(plainLines[1].includes('&lt;img src=x onerror=alert(1)&gt;'))

  const xmlLines = highlightCodeLines('<svg><animate onbegin=alert(1) /></svg>', 'xml')
  assert.equal(xmlLines.length, 1)
  assert.ok(!/<(?:svg|animate)\b/i.test(xmlLines[0]))
  assert.ok(xmlLines[0].includes('<span class="hljs-'))

  const codeSanitized = sanitizeCodeHtml(
    '<span class="hljs-keyword">const</span><img src=x onerror=alert(1)><span class="evil" onclick="alert(1)">x</span>',
  )
  assert.ok(codeSanitized.includes('<span class="hljs-keyword">const</span>'))
  assert.ok(!/<img\b/i.test(codeSanitized))
  assert.ok(!/onclick/i.test(codeSanitized))
  assert.ok(!/class="evil"/i.test(codeSanitized))
})

test('ChatWorkspace.vue and RightPanel.vue both route all v-html sinks through sanitized helpers', () => {
  const chatVue = readFileSync(resolve(__dirname, '../src/components/ChatWorkspace.vue'), 'utf8')
  const rightPanelVue = readFileSync(resolve(__dirname, '../src/components/RightPanel.vue'), 'utf8')

  const chatVHtmlMatches = [...chatVue.matchAll(/v-html="([^"]+)"/g)].map((m) => m[1])
  assert.deepEqual(chatVHtmlMatches, ['seg.html'])
  assert.match(chatVue, /renderStreamingMarkdown\(msg\.content/)
  assert.match(chatVue, /finalizeStreamBlocks\(msg\.content/)

  const rightPanelVHtmlMatches = [...rightPanelVue.matchAll(/v-html="([^"]+)"/g)].map((m) => m[1])
  assert.deepEqual(rightPanelVHtmlMatches, ['renderMarkdown(workspaceStore.activeFileTab.content)'])
  assert.match(rightPanelVue, /defineAsyncComponent\(\(\) => import\(['"]\.\/MonacoCodeEditor\.vue['"]\)\)/)
  assert.match(rightPanelVue, /defineAsyncComponent\(\(\) => import\(['"]\.\/MonacoDiffEditor\.vue['"]\)\)/)
})

test('Positive cases: code blocks, callouts, tables, safe links, <br>, and valid base64 raster images render properly', () => {
  const md = [
    '> [!WARNING]',
    '> 注意检查 `verify-stamp.mjs`',
    '',
    '| 列A | 列B |',
    '| :--- | ---: |',
    '| 1 | 2 |',
    '',
    '- [x] 已完成',
    '- [ ] 待处理',
    '',
    '第一行<br>第二行',
    '',
    '[安全官网](https://example.com) 与 [邮件](mailto:sec@example.com)',
    '',
    '![png图](data:image/png;base64,iVBORw0KGgo=)',
    '![webp图](data:image/webp;base64,UklGRh4=)',
    '',
    '```ts',
    'const answer: number = 42',
    '```',
  ].join('\n')

  const html = renderMarkdown(md)
  assert.match(html, /class="md-callout md-callout-warning"/)
  assert.match(html, /<div class="md-callout-title">注意<\/div>/)
  assert.match(html, /<div class="md-table-wrap" tabindex="0" role="region" aria-label="数据表格"><table>/)
  assert.match(html, /align="left"/)
  assert.match(html, /align="right"/)
  assert.match(html, /type="checkbox"/)
  assert.match(html, /<br>/)
  assert.match(html, /<a[^>]*href="https:\/\/example\.com"[^>]*target="_blank"[^>]*rel="noopener noreferrer"/)
  assert.match(html, /<a[^>]*href="mailto:sec@example\.com"/)
  assert.match(html, /<img[^>]*src="data:image\/png;base64,iVBORw0KGgo="/)
  assert.match(html, /<img[^>]*src="data:image\/webp;base64,UklGRh4="/)
  assert.match(html, /class="code-copy-btn"[^>]*data-copy-code="/)
  assert.match(html, /class="hljs language-ts"/)

  assert.equal(isSafeInlineImageDataUri('data:image/jpeg;base64,/9j/4AAQ'), true)
  assert.equal(isSafeInlineImageDataUri('data:image/gif;base64,R0lGODlh'), true)
  assert.equal(isSafeHref('https://example.com/path?a=1#h'), true)
  assert.equal(isSafeHref('mailto:sec@example.com'), true)
})
