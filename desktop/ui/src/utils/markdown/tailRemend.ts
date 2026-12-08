/**
 * Streaming Markdown tail repair (`tailRemend`) and frozen/final escaping.
 *
 * Fixed priority order (NEVER reorder):
 *   0  singleTilde
 *   5  comparisonOperators
 *   10 htmlTags
 *   15 setextHeadings
 *   20 links (early return on incomplete link/image)
 *   30-42 emphasis (***, **, __, *, _)
 *   50 inlineCode
 *   60 strikethrough (~~ only)
 *   70 katex ($$ display math only; single $ currency is never treated as math)
 */

export interface TailRemendStepMeta {
  readonly priority: number
  readonly name: string
  readonly frozenAllowed: boolean
}

export const TAIL_REMEND_STEP_ORDER: readonly TailRemendStepMeta[] = [
  { priority: 0, name: 'singleTilde', frozenAllowed: true },
  { priority: 5, name: 'comparisonOperators', frozenAllowed: true },
  { priority: 10, name: 'htmlTags', frozenAllowed: false },
  { priority: 15, name: 'setextHeadings', frozenAllowed: false },
  { priority: 20, name: 'links', frozenAllowed: false },
  { priority: 30, name: 'emphasisTriple', frozenAllowed: false },
  { priority: 34, name: 'emphasisDoubleAsterisk', frozenAllowed: false },
  { priority: 36, name: 'emphasisDoubleUnderscore', frozenAllowed: false },
  { priority: 40, name: 'emphasisSingleAsterisk', frozenAllowed: false },
  { priority: 42, name: 'emphasisSingleUnderscore', frozenAllowed: false },
  { priority: 50, name: 'inlineCode', frozenAllowed: false },
  { priority: 60, name: 'strikethrough', frozenAllowed: false },
  { priority: 70, name: 'katex', frozenAllowed: false },
] as const

export interface TailRemendOptions {
  isCodeBlock?: boolean
}

interface TextSegment {
  text: string
  isCode: boolean
  isUnclosedCode: boolean
}

function splitInlineCodeSegments(input: string): TextSegment[] {
  const segments: TextSegment[] = []
  let plainStart = 0
  let i = 0

  while (i < input.length) {
    // Skip fenced code blocks at line start (``` or ~~~) so multi-block text never mutates code fences.
    if ((i === 0 || input[i - 1] === '\n') && (input[i] === ' ' || input[i] === '`' || input[i] === '~')) {
      const lineBreakIdx = input.indexOf('\n', i)
      const firstLine = lineBreakIdx === -1 ? input.slice(i) : input.slice(i, lineBreakIdx)
      const fenceMatch = firstLine.match(/^[ ]{0,3}(`{3,}|~{3,})(.*)$/)
      if (fenceMatch) {
        const fenceChar = fenceMatch[1][0]
        const fenceLen = fenceMatch[1].length
        const info = fenceMatch[2] ?? ''
        if (!(fenceChar === '`' && info.includes('`'))) {
          if (i > plainStart) {
            segments.push({ text: input.slice(plainStart, i), isCode: false, isUnclosedCode: false })
          }
          if (lineBreakIdx === -1) {
            segments.push({ text: input.slice(i), isCode: true, isUnclosedCode: false })
            plainStart = input.length
            break
          }
          let scan = lineBreakIdx + 1
          let closeEnd = -1
          while (scan < input.length) {
            const nextNl = input.indexOf('\n', scan)
            const lineEnd = nextNl === -1 ? input.length : nextNl
            const lineText = input.slice(scan, lineEnd)
            const closeMatch = lineText.match(/^[ ]{0,3}(`{3,}|~{3,})[ \t]*$/)
            if (closeMatch && closeMatch[1][0] === fenceChar && closeMatch[1].length >= fenceLen) {
              closeEnd = nextNl === -1 ? input.length : nextNl + 1
              break
            }
            if (nextNl === -1) break
            scan = nextNl + 1
          }
          if (closeEnd !== -1) {
            segments.push({ text: input.slice(i, closeEnd), isCode: true, isUnclosedCode: false })
            i = closeEnd
            plainStart = closeEnd
            continue
          }
          segments.push({ text: input.slice(i), isCode: true, isUnclosedCode: false })
          plainStart = input.length
          break
        }
      }
    }

    if (input[i] === '\\' && i + 1 < input.length) {
      i += 2
      continue
    }

    if (input[i] !== '`') {
      i += 1
      continue
    }

    let openLen = 0
    const openStart = i
    while (i < input.length && input[i] === '`') {
      openLen += 1
      i += 1
    }

    // Find matching closing backtick run of exact same length.
    let closeStart = -1
    let closeEnd = -1
    let scan = i
    while (scan < input.length) {
      if (input[scan] === '`') {
        const runStart = scan
        let runLen = 0
        while (scan < input.length && input[scan] === '`') {
          runLen += 1
          scan += 1
        }
        if (runLen === openLen) {
          closeStart = runStart
          closeEnd = scan
          break
        }
      } else {
        scan += 1
      }
    }

    if (openStart > plainStart) {
      segments.push({
        text: input.slice(plainStart, openStart),
        isCode: false,
        isUnclosedCode: false,
      })
    }

    if (closeStart !== -1) {
      segments.push({
        text: input.slice(openStart, closeEnd),
        isCode: true,
        isUnclosedCode: false,
      })
      i = closeEnd
      plainStart = closeEnd
    } else {
      segments.push({
        text: input.slice(openStart),
        isCode: true,
        isUnclosedCode: true,
      })
      plainStart = input.length
      break
    }
  }

  if (plainStart < input.length) {
    segments.push({
      text: input.slice(plainStart),
      isCode: false,
      isUnclosedCode: false,
    })
  }

  return segments
}

function transformPlainSegments(input: string, fn: (plain: string) => string): string {
  const segments = splitInlineCodeSegments(input)
  return segments.map((seg) => (seg.isCode ? seg.text : fn(seg.text))).join('')
}

function isFencedCodeStart(text: string): boolean {
  return /^[ ]{0,3}(?:`{3,}|~{3,})/.test(text)
}

/**
 * Step 0: Escape single tildes (`~100`, `~50ms`, `~foo~`) while leaving `~~` and `~~~` intact.
 */
function step0SingleTilde(text: string): string {
  return transformPlainSegments(text, (plain) =>
    plain.replace(/(?<!\\)(?<!~)~(?!~)/g, '\\~'),
  )
}

/**
 * Step 5: Escape comparison `<` attached to operands (`a<b`, `x<=y`, `a<b>c`, `Vec<T>`)
 * that could be mistaken for HTML tags, without breaking `C++`, `a==b`, `a != b`,
 * `a < b && c > d`, or `<br>`.
 */
function step5ComparisonOperators(text: string): string {
  return transformPlainSegments(text, (plain) =>
    plain.replace(/(?<=[A-Za-z0-9_)\]])<(?!br\s*\/?>)(?=[A-Za-z0-9_=])/gi, '&lt;'),
  )
}

/**
 * Step 10: Strip an incomplete trailing HTML tag or HTML comment at the very end
 * of a streaming block so partial raw HTML does not flicker.
 */
function step10HtmlTags(text: string): string {
  const segments = splitInlineCodeSegments(text)
  if (segments.length === 0) return text
  const last = segments[segments.length - 1]
  if (last.isCode) return text

  // Incomplete HTML comment at tail.
  let updated = last.text.replace(/<!--(?![\s\S]*-->)[\s\S]*$/, '')
  // Incomplete opening/closing HTML tag at tail (must start with letter, `/`, or `!`, never `< `).
  updated = updated.replace(/<(?:\/?[A-Za-z][A-Za-z0-9-]{0,30}(?:\s+[^>\n]*)?|!DOCTYPE[^>\n]*)$/i, (match) => {
    // Preserve incomplete autolink prefixes like `<https://` so link/text is not eaten.
    if (/^<https?:/i.test(match)) return match
    return ''
  })

  if (updated === last.text) return text
  return segments
    .slice(0, -1)
    .map((s) => s.text)
    .concat(updated)
    .join('')
}

/**
 * Step 15: Prevent an incomplete trailing `-`, `--`, or `=` line right after a paragraph
 * from prematurely flashing the paragraph as a Setext heading while streaming.
 */
function step15SetextHeadings(text: string): string {
  const lastNewline = text.lastIndexOf('\n')
  if (lastNewline === -1) return text

  const prevPart = text.slice(0, lastNewline)
  const trailingLine = text.slice(lastNewline + 1)
  if (!trailingLine) return text

  // Only guard when previous line is non-blank (otherwise it cannot form a setext heading).
  const prevLineStart = prevPart.lastIndexOf('\n') + 1
  const prevLine = prevPart.slice(prevLineStart)
  if (/^[ \t]*$/.test(prevLine)) return text

  const match = trailingLine.match(/^([ \t]*)(-{1,2}|=+)([ \t]*)$/)
  if (!match) return text

  return `${prevPart}\n${match[1]}\\${match[2]}${match[3]}`
}

/**
 * Step 20: Detect unclosed `[label` or `[label](url` (outside inline code).
 * Returns `{ hasUnclosedLink: true }` so `repairStreamingTail` performs an immediate
 * early return without corrupting URLs or later emphasis.
 */
function step20Links(text: string): { text: string; earlyReturn: boolean } {
  const segments = splitInlineCodeSegments(text)
  let bracketDepth = 0
  let inLinkUrlParens = false
  let parenDepth = 0

  for (const seg of segments) {
    if (seg.isCode) continue
    const s = seg.text
    for (let i = 0; i < s.length; i += 1) {
      const ch = s[i]
      if (ch === '\\' && i + 1 < s.length) {
        i += 1
        continue
      }

      if (inLinkUrlParens) {
        if (ch === '(') {
          parenDepth += 1
        } else if (ch === ')') {
          parenDepth -= 1
          if (parenDepth <= 0) {
            inLinkUrlParens = false
            parenDepth = 0
          }
        }
        continue
      }

      if (ch === '[') {
        bracketDepth += 1
      } else if (ch === ']') {
        if (bracketDepth > 0) {
          bracketDepth -= 1
          if (bracketDepth === 0 && s[i + 1] === '(') {
            inLinkUrlParens = true
            parenDepth = 1
            i += 1
          }
        }
      }
    }
  }

  if (bracketDepth > 0 || inLinkUrlParens) {
    return { text, earlyReturn: true }
  }
  return { text, earlyReturn: false }
}

interface EmphasisDelimiter {
  marker: '***' | '___' | '**' | '__' | '*' | '_'
}

function isWordChar(ch: string | undefined): boolean {
  return ch !== undefined && /[A-Za-z0-9_]/.test(ch)
}

function isWhitespace(ch: string | undefined): boolean {
  return ch === undefined || /\s/.test(ch)
}

/**
 * Steps 30-42: Close unclosed emphasis delimiters (`***`, `___`, `**`, `__`, `*`, `_`)
 * in LIFO order while respecting list bullets, thematic breaks, intraword `_`, and code spans.
 */
function step30To42Emphasis(text: string): string {
  const segments = splitInlineCodeSegments(text)
  // If an unclosed inline code span is open at the very end, do not inject emphasis markers inside it.
  if (segments.some((s) => s.isUnclosedCode)) {
    return text
  }

  const stack: EmphasisDelimiter[] = []

  for (let segIdx = 0; segIdx < segments.length; segIdx += 1) {
    const seg = segments[segIdx]
    if (seg.isCode) continue

    const s = seg.text
    let lineStart = true
    let i = 0

    while (i < s.length) {
      const ch = s[i]
      if (ch === '\n') {
        lineStart = true
        i += 1
        continue
      }

      if (ch === '\\' && i + 1 < s.length) {
        lineStart = false
        i += 2
        continue
      }

      // Skip thematic breaks on their own line (`***`, `---`, `___`).
      if (lineStart) {
        const lineEndIdx = s.indexOf('\n', i)
        const lineSlice = lineEndIdx === -1 ? s.slice(i) : s.slice(i, lineEndIdx)
        if (/^[ ]{0,3}(?:(\*[ \t]*){3,}|(_[ \t]*){3,}|(-[ \t]*){3,})$/.test(lineSlice)) {
          i = lineEndIdx === -1 ? s.length : lineEndIdx
          continue
        }
        // Skip list bullet `* ` at line start.
        const bulletMatch = lineSlice.match(/^[ ]{0,3}\*[ \t]+/)
        if (bulletMatch) {
          lineStart = false
          i += bulletMatch[0].length
          continue
        }
      }

      if (ch !== '*' && ch !== '_') {
        if (!/[ \t]/.test(ch)) {
          lineStart = false
        }
        i += 1
        continue
      }

      lineStart = false
      const runChar = ch
      let runLen = 0
      const runStart = i
      while (i < s.length && s[i] === runChar) {
        runLen += 1
        i += 1
      }

      const prevCh = runStart > 0 ? s[runStart - 1] : undefined
      const nextCh = i < s.length ? s[i] : undefined

      // CommonMark intraword underscore never opens/closes emphasis.
      if (runChar === '_' && isWordChar(prevCh) && isWordChar(nextCh)) {
        continue
      }

      if (runLen > 3) {
        continue
      }

      const marker = runChar.repeat(runLen) as EmphasisDelimiter['marker']
      const canClose = !isWhitespace(prevCh) && !(runChar === '_' && isWordChar(nextCh))
      const canOpen = !isWhitespace(nextCh) && !(runChar === '_' && isWordChar(prevCh))

      // Try closing an existing matching opener on stack first.
      if (canClose) {
        let matchIdx = -1
        for (let sIdx = stack.length - 1; sIdx >= 0; sIdx -= 1) {
          if (stack[sIdx].marker === marker) {
            matchIdx = sIdx
            break
          }
        }
        if (matchIdx !== -1) {
          stack.splice(matchIdx, 1)
          continue
        }
        // Handle split close: `***text**` leaves `*` open.
        if (runLen === 2 && stack.length > 0 && stack[stack.length - 1].marker === (runChar.repeat(3) as '***' | '___')) {
          stack[stack.length - 1] = { marker: runChar as '*' | '_' }
          continue
        }
        if (runLen === 1 && stack.length > 0 && stack[stack.length - 1].marker === (runChar.repeat(2) as '**' | '__')) {
          stack[stack.length - 1] = { marker: runChar as '*' | '_' }
          continue
        }
      }

      if (canOpen) {
        stack.push({ marker })
      }
    }
  }

  if (stack.length === 0) return text

  let closing = ''
  for (let idx = stack.length - 1; idx >= 0; idx -= 1) {
    closing += stack[idx].marker
  }
  return text + closing
}

/**
 * Step 50: Close an unclosed inline code backtick span if it contains content after the opener.
 */
function step50InlineCode(text: string): string {
  const segments = splitInlineCodeSegments(text)
  const unclosed = segments.find((s) => s.isUnclosedCode)
  if (!unclosed) return text

  const match = unclosed.text.match(/^(`+)([\s\S]*)$/)
  if (!match) return text
  const opener = match[1]
  const body = match[2]
  if (body.length === 0) return text

  // If body ends with a backtick, pad a space per CommonMark so closing run stays distinct.
  const needsPad = body.endsWith('`')
  return needsPad ? `${text} ${opener}` : `${text}${opener}`
}

/**
 * Step 60: Close an unclosed GFM `~~` double-tilde strikethrough.
 */
function step60Strikethrough(text: string): string {
  const segments = splitInlineCodeSegments(text)
  let open = false
  let hasContentSinceOpen = false

  for (const seg of segments) {
    if (seg.isCode) {
      if (open) hasContentSinceOpen = true
      continue
    }

    const s = seg.text
    for (let i = 0; i < s.length; i += 1) {
      if (s[i] === '\\' && i + 1 < s.length) {
        if (open) hasContentSinceOpen = true
        i += 1
        continue
      }
      if (s[i] === '~' && s[i + 1] === '~' && s[i + 2] !== '~') {
        if (!open) {
          open = true
          hasContentSinceOpen = false
        } else {
          open = false
          hasContentSinceOpen = false
        }
        i += 1
        continue
      }
      if (open && !/\s/.test(s[i])) {
        hasContentSinceOpen = true
      }
    }
  }

  if (open && hasContentSinceOpen) {
    return `${text}~~`
  }
  return text
}

/**
 * Step 70: Close unclosed `$$` display math blocks ONLY (never single-`$` currency like `$100`).
 */
function step70Katex(text: string): string {
  const segments = splitInlineCodeSegments(text)
  let open = false
  let hasContentSinceOpen = false
  let isMultiline = false

  for (const seg of segments) {
    if (seg.isCode) {
      if (open) hasContentSinceOpen = true
      continue
    }

    const s = seg.text
    for (let i = 0; i < s.length; i += 1) {
      if (s[i] === '\\' && i + 1 < s.length) {
        if (open) hasContentSinceOpen = true
        i += 1
        continue
      }
      if (s[i] === '$' && s[i + 1] === '$') {
        if (!open) {
          open = true
          hasContentSinceOpen = false
          isMultiline = false
        } else {
          open = false
          hasContentSinceOpen = false
          isMultiline = false
        }
        i += 1
        continue
      }
      if (open) {
        if (s[i] === '\n') isMultiline = true
        if (!/\s/.test(s[i])) hasContentSinceOpen = true
      }
    }
  }

  if (open && hasContentSinceOpen) {
    return isMultiline ? `${text}\n$$` : `${text}$$`
  }
  return text
}

/**
 * Frozen blocks & final end-of-stream content ONLY run steps 0 (`singleTilde`)
 * and 5 (`comparisonOperators`), and NEVER auto-close links/emphasis/code/strikethrough/katex.
 */
export function escapeFrozenOrFinal(text: string, options?: TailRemendOptions): string {
  if (!text) return ''
  if (options?.isCodeBlock || isFencedCodeStart(text)) return text

  let current = step0SingleTilde(text)
  current = step5ComparisonOperators(current)
  return current
}

/**
 * Full streaming tail repair pipeline (`0 -> 5 -> 10 -> 15 -> 20 (early return) -> 30-42 -> 50 -> 60 -> 70`)
 * intended exclusively for the trailing active block while streaming.
 */
export function repairStreamingTail(text: string, options?: TailRemendOptions): string {
  if (!text) return ''
  if (options?.isCodeBlock || isFencedCodeStart(text)) return text

  let current = step0SingleTilde(text)
  current = step5ComparisonOperators(current)
  current = step10HtmlTags(current)
  current = step15SetextHeadings(current)

  const linkResult = step20Links(current)
  current = linkResult.text
  if (linkResult.earlyReturn) {
    return current
  }

  current = step30To42Emphasis(current)
  current = step50InlineCode(current)
  current = step60Strikethrough(current)
  current = step70Katex(current)

  return current
}
