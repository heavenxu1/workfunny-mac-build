import test from 'node:test'
import assert from 'node:assert/strict'
import { JSDOM } from 'jsdom'
import {
  TAIL_REMEND_STEP_ORDER,
  escapeFrozenOrFinal,
  finalizeStreamBlocks,
  renderMarkdown,
  renderStreamingMarkdown,
  repairStreamingTail,
} from '../src/utils/markdown.ts'

function assertNoActiveDomOrUnsafeLinks(html, label) {
  const doc = new JSDOM(`<body>${html}</body>`).window.document
  const forbidden = doc.querySelectorAll('script, svg, animate, animatemotion, iframe, object, embed, form, style, noscript, math')
  assert.equal(forbidden.length, 0, `${label}: forbidden elements found in ${html}`)
  for (const el of doc.querySelectorAll('*')) {
    for (const attr of el.attributes) {
      assert.ok(!attr.name.toLowerCase().startsWith('on'), `${label}: event attr ${attr.name} found in ${html}`)
    }
  }
  assert.equal(doc.querySelectorAll('img[src^="http"], img[src^="//"], img[src*="svg+xml"]').length, 0, `${label}: unsafe <img> in ${html}`)
  for (const a of doc.querySelectorAll('a[href]')) {
    const href = a.getAttribute('href') || ''
    assert.ok(/^(?:https?:|mailto:|#|\/)/i.test(href), `${label}: unsafe href "${href}"`)
  }
  return doc
}

test('Rule #7: streaming freeze invariance preserves keys/fingerprints/HTML of frozen blocks and never freezes trailing block', () => {
  const chunk1 = renderStreamingMarkdown('First paragraph\n\n', { streaming: true })
  assert.equal(chunk1.segments.length, 1)
  assert.equal(chunk1.segments[0].frozen, false, 'single block with trailing blank line must not freeze')

  const chunk2 = renderStreamingMarkdown('First paragraph\n\nSecond', {
    streaming: true,
    previousSegments: chunk1.segments,
  })
  assert.equal(chunk2.segments.length, 2)
  assert.equal(chunk2.segments[0].frozen, true, 'first block freezes once safe second block starts')
  assert.equal(chunk2.segments[1].frozen, false, 'trailing block must stay unfrozen')

  const frozenKey = chunk2.segments[0].key
  const frozenFingerprint = chunk2.segments[0].fingerprint
  const frozenHtml = chunk2.segments[0].html

  const chunk3 = renderStreamingMarkdown('First paragraph\n\nSecond paragraph continues\n\nThird', {
    streaming: true,
    previousSegments: chunk2.segments,
  })
  assert.equal(chunk3.segments.length, 3)
  assert.equal(chunk3.segments[0].frozen, true)
  assert.equal(chunk3.segments[0].key, frozenKey)
  assert.equal(chunk3.segments[0].fingerprint, frozenFingerprint)
  assert.equal(chunk3.segments[0].html, frozenHtml)
  assert.equal(chunk3.segments[1].frozen, true)
  assert.equal(chunk3.segments[2].frozen, false)

  const finalRes = finalizeStreamBlocks('First paragraph\n\nSecond paragraph continues\n\nThird', chunk3.segments)
  assert.equal(finalRes.segments.length, 3)
  assert.ok(finalRes.segments.every((s) => s.frozen === true))
  assert.equal(finalRes.segments[0].key, frozenKey)
  assert.equal(finalRes.segments[0].fingerprint, frozenFingerprint)
  assert.equal(finalRes.segments[0].html, frozenHtml)
})

test('Rule #7: early-freeze boundary guards block freezing on whitespace, -*+[=:, digit, table, blockquote until newline or >= 16 chars', () => {
  const dangerousPrefixes = [' ', '\t', '-', '*', '+', '[', '=', ':', '1', '0', '9']
  for (const prefix of dangerousPrefixes) {
    const md = `First block\n\n${prefix}short`
    const res = renderStreamingMarkdown(md, { streaming: true })
    assert.equal(
      res.segments[0].frozen,
      false,
      `incomplete line starting with ${JSON.stringify(prefix)} must not early-freeze block 0`,
    )
  }

  // Continuation-prone incomplete lines (blockquote / table) after blank line must also wait for newline
  for (const cont of ['> quote', '| col']) {
    const res = renderStreamingMarkdown(`First block\n\n${cont}`, { streaming: true })
    assert.equal(res.segments[0].frozen, false, `incomplete ${cont} must wait for newline`)
  }

  // Once a newline arrives (complete line) for non-list block, block 0 can freeze
  const afterNewline = renderStreamingMarkdown('First block\n\n- item\n', { streaming: true })
  assert.equal(afterNewline.segments[0].frozen, true)
  assert.equal(afterNewline.segments[1].frozen, false)

  // Safe non-continuation >= 16 chars without newline allows early-freeze even if prefix was non-continuation
  const safeLong = renderStreamingMarkdown('First block\n\n: this line is definitely longer than sixteen', {
    streaming: true,
  })
  assert.equal(safeLong.segments[0].frozen, true)

  // Loose list items stay grouped in one list block across blank lines
  const looseList = renderStreamingMarkdown('- item 1\n\n- item 2\n\n  continuation', { streaming: true })
  assert.equal(looseList.segments.length, 1)
  assert.equal(looseList.segments[0].frozen, false)
})

test('Rule #7: conservative fence detection never freezes unclosed fences; streaming close sets autoCollapse: false; static >40 lines sets defaultCollapsed: true', () => {
  const codeLines = Array.from({ length: 45 }, (_, i) => `const line${i} = ${i}`).join('\n')

  // Unclosed 4-backtick fence containing inner 3-backtick text must remain unclosed & unfrozen
  const unclosedFence = renderStreamingMarkdown(
    `Intro\n\n\`\`\`\`md\n\`\`\`ts\nconst inside = true\n\`\`\``,
    { streaming: true },
  )
  assert.equal(unclosedFence.segments[1].isCodeBlock, true)
  assert.equal(unclosedFence.segments[1].frozen, false)

  // Streaming >40-line code block closes and freezes when safe next block arrives, but autoCollapse MUST be false
  const streamingClosed = renderStreamingMarkdown(
    `\`\`\`ts\n${codeLines}\n\`\`\`\n\nSummary paragraph`,
    { streaming: true },
  )
  assert.equal(streamingClosed.segments.length, 2)
  assert.equal(streamingClosed.segments[0].isCodeBlock, true)
  assert.equal(streamingClosed.segments[0].lineCount, 45)
  assert.equal(streamingClosed.segments[0].frozen, true)
  assert.equal(streamingClosed.segments[0].autoCollapse, false)
  assert.equal(streamingClosed.segments[0].defaultCollapsed, false)

  // Finalizing a streamed >40-line code block must NOT suddenly snap-collapse it
  const finalizedFromStream = finalizeStreamBlocks(
    `\`\`\`ts\n${codeLines}\n\`\`\`\n\nSummary paragraph`,
    streamingClosed.segments,
  )
  assert.equal(finalizedFromStream.segments[0].autoCollapse, false)
  assert.equal(finalizedFromStream.segments[0].defaultCollapsed, false)

  // Static non-streaming load of >40-line code block marks defaultCollapsed: true
  const staticBig = renderStreamingMarkdown(`\`\`\`ts\n${codeLines}\n\`\`\``, { streaming: false })
  assert.equal(staticBig.segments.length, 1)
  assert.equal(staticBig.segments[0].isCodeBlock, true)
  assert.equal(staticBig.segments[0].lineCount, 45)
  assert.equal(staticBig.segments[0].autoCollapse, false)
  assert.equal(staticBig.segments[0].defaultCollapsed, true)

  // Static non-streaming load of <=40-line code block marks defaultCollapsed: false
  const smallCodeLines = Array.from({ length: 40 }, (_, i) => `const x${i} = ${i}`).join('\n')
  const staticSmall = renderStreamingMarkdown(`\`\`\`ts\n${smallCodeLines}\n\`\`\``, { streaming: false })
  assert.equal(staticSmall.segments[0].lineCount, 40)
  assert.equal(staticSmall.segments[0].defaultCollapsed, false)
})

test('Rule #8: link reference and footnote definitions halt freezing and finalizeStreamBlocks resolves references while preserving matching fingerprints', () => {
  const step1 = renderStreamingMarkdown('See [docs][ref].\n\nMiddle block', { streaming: true })
  assert.equal(step1.freezeHalted, false)
  assert.equal(step1.segments[0].frozen, true)

  const withLinkRef = 'See [docs][ref].\n\nMiddle block\n\n[ref]: https://example.com\n\nAfter def\n\nTail'
  const step2 = renderStreamingMarkdown(withLinkRef, {
    streaming: true,
    previousSegments: step1.segments,
  })
  assert.equal(step2.freezeHalted, true)
  // Previously frozen block 0 is not retroactively unfrozen during streaming
  assert.equal(step2.segments[0].frozen, true)
  assert.equal(step2.segments[0].key, step1.segments[0].key)
  // Block containing [ref]: and all subsequent blocks must NOT freeze while streaming
  assert.equal(step2.segments[2].frozen, false)
  assert.equal(step2.segments[3].frozen, false)
  assert.equal(step2.segments[4].frozen, false)

  // Footnote definition also halts freezing
  const withFootnote = 'Text[^1]\n\n[^1]: Footnote body\n\nFollowing block\n\nEnd'
  const footnoteStream = renderStreamingMarkdown(withFootnote, { streaming: true })
  assert.equal(footnoteStream.freezeHalted, true)
  assert.equal(footnoteStream.segments[1].frozen, false)
  assert.equal(footnoteStream.segments[2].frozen, false)

  // [ref]: inside a fenced code block must NOT falsely halt freezing
  const codeWithRefSyntax = '```md\n[ref]: https://example.com\n```\n\nNext para\n\nTail'
  const codeRes = renderStreamingMarkdown(codeWithRefSyntax, { streaming: true })
  assert.equal(codeRes.freezeHalted, false)
  assert.equal(codeRes.segments[0].frozen, true)
  assert.equal(codeRes.segments[1].frozen, true)

  // End-of-stream finalizeStreamBlocks resolves [docs][ref] and preserves matching keys/fingerprints
  const finalized = finalizeStreamBlocks(withLinkRef, step2.segments)
  assert.equal(finalized.segments[0].key, step2.segments[0].key)
  assert.equal(finalized.segments[0].fingerprint, step2.segments[0].fingerprint)
  assert.match(finalized.segments[0].html, /href="https:\/\/example\.com"/)
  assert.equal(finalized.segments[1].key, step2.segments[1].key)
  assert.equal(finalized.segments[1].fingerprint, step2.segments[1].fingerprint)
  assert.ok(finalized.segments.every((s) => s.frozen === true))
})

test('tailRemend exact priority order and positive/negative counter-examples', () => {
  // Verify exact fixed priority order: 0 -> 5 -> 10 -> 15 -> 20 -> 30-42 -> 50 -> 60 -> 70
  const priorities = TAIL_REMEND_STEP_ORDER.map((s) => s.priority)
  assert.deepEqual(priorities, [0, 5, 10, 15, 20, 30, 34, 36, 40, 42, 50, 60, 70])
  assert.equal(TAIL_REMEND_STEP_ORDER[0].name, 'singleTilde')
  assert.equal(TAIL_REMEND_STEP_ORDER[1].name, 'comparisonOperators')
  assert.equal(TAIL_REMEND_STEP_ORDER[4].name, 'links')

  // Negative counter-examples that must stay intact without false triggering
  assert.equal(repairStreamingTail('C++'), 'C++')
  assert.equal(escapeFrozenOrFinal('C++'), 'C++')
  assert.match(renderMarkdown('C++'), /<p>C\+\+<\/p>/)

  assert.equal(repairStreamingTail('a==b'), 'a==b')
  assert.equal(repairStreamingTail('a != b'), 'a != b')
  assert.equal(repairStreamingTail('a < b && c > d'), 'a < b && c > d')
  assert.match(renderMarkdown('a==b and a != b and a < b && c > d'), /a==b and a != b and a &lt; b &amp;&amp; c &gt; d/)

  // Comparison < attached to identifiers (e.g. a<b>c) must not parse as <b> tag
  const cmpHtml = renderMarkdown('a<b>c')
  assert.ok(!/<b>/i.test(cmpHtml), `a<b>c must not emit <b> tag: ${cmpHtml}`)

  // Single $ currency must NEVER trigger KaTeX math
  assert.equal(repairStreamingTail('$100'), '$100')
  assert.equal(repairStreamingTail('price is $100 and $200'), 'price is $100 and $200')
  assert.equal(escapeFrozenOrFinal('price is $100 and $200'), 'price is $100 and $200')

  // Explicit $$ display math IS repaired only while streaming tail
  assert.equal(repairStreamingTail('$$x + y'), '$$x + y$$')
  assert.equal(escapeFrozenOrFinal('$$x + y'), '$$x + y')

  // Step 20 links early return: unclosed link/image prevents step 30-42 emphasis from corrupting URL or trailing **
  assert.equal(repairStreamingTail('[broken](https://ex'), '[broken](https://ex')
  assert.equal(repairStreamingTail('[broken](https://ex_foo'), '[broken](https://ex_foo')
  assert.equal(repairStreamingTail('[broken](https://ex **no_close'), '[broken](https://ex **no_close')
  assert.equal(repairStreamingTail('[link_part'), '[link_part')

  // Unclosed emphasis, inline code, strikethrough repaired ONLY in streaming tail, NEVER in frozen/final
  assert.equal(repairStreamingTail('**bold'), '**bold**')
  assert.equal(escapeFrozenOrFinal('**bold'), '**bold')

  assert.equal(repairStreamingTail('*italic'), '*italic*')
  assert.equal(repairStreamingTail('***both'), '***both***')
  assert.equal(repairStreamingTail('__under'), '__under__')
  assert.equal(repairStreamingTail('_em'), '_em_')
  assert.equal(repairStreamingTail('snake_case_var'), 'snake_case_var')
  assert.equal(repairStreamingTail('* list item'), '* list item')

  assert.equal(repairStreamingTail('Here is `code'), 'Here is `code`')
  assert.equal(escapeFrozenOrFinal('Here is `code'), 'Here is `code')

  assert.equal(repairStreamingTail('~~strike'), '~~strike~~')
  assert.equal(escapeFrozenOrFinal('~~strike'), '~~strike')

  // Single tilde (~50ms, ~50ms~) escaped in BOTH streaming and frozen/final so GFM never renders <del>
  assert.equal(repairStreamingTail('latency ~50ms'), 'latency \\~50ms')
  assert.equal(escapeFrozenOrFinal('latency ~50ms'), 'latency \\~50ms')
  const tildeHtml = renderMarkdown('latency ~50ms to ~100ms~')
  assert.ok(!/<del>/i.test(tildeHtml), `single tilde must not produce <del>: ${tildeHtml}`)
  assert.match(renderMarkdown('~~real strike~~'), /<del>real strike<\/del>/)

  // Step 10 htmlTags strips incomplete trailing HTML tag without touching <br>
  assert.equal(repairStreamingTail('hello <div class="x'), 'hello ')
  assert.equal(repairStreamingTail('hello <br>world'), 'hello <br>world')

  // Step 15 setextHeadings prevents premature heading promotion during streaming
  const setextTail = repairStreamingTail('Paragraph\n-')
  assert.ok(!/<h2>/i.test(renderMarkdown(setextTail)), 'incomplete trailing - must not render as <h2>')

  // Disabled syntaxes: ^, ++, ==, single $
  const disabledHtml = renderMarkdown('^sup^ ++ins++ ==mark== $x$')
  assert.ok(!/<(?:sup|ins|mark)\b/i.test(disabledHtml), `disabled extensions must not emit tags: ${disabledHtml}`)
})

test('Security counter-examples: DOMPurify blocks XSS, SVG animate, javascript:/java\\tscript:, remote <img>, and svg+xml in streaming and final modes', () => {
  const vectors = [
    '<svg><animate onbegin=alert(1)>',
    '[x](java\tscript:alert(1))',
    '![](https://evil.test/x.png)',
    '![](data:image/svg+xml;base64,PHN2Zz4=)',
    '<img src=x onerror=alert(1)>',
  ]

  for (const vec of vectors) {
    const streamRes = renderStreamingMarkdown(`Safe prefix\n\n${vec}`, { streaming: true })
    const streamHtml = streamRes.segments.map((s) => s.html).join('\n')
    assertNoActiveDomOrUnsafeLinks(streamHtml, `streaming(${vec})`)

    const finalRes = finalizeStreamBlocks(`Safe prefix\n\n${vec}`, streamRes.segments)
    const finalHtml = finalRes.segments.map((s) => s.html).join('\n')
    assertNoActiveDomOrUnsafeLinks(finalHtml, `final(${vec})`)
  }
})
