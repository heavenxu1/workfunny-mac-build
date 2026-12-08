/**
 * Deterministic complete-line streaming Markdown block segmenter (Rules #7 and #8).
 */

export interface RawStreamBlock {
  key: string
  text: string
  frozen: boolean
  fingerprint: string
  isCodeBlock: boolean
  lineCount: number
  autoCollapse: boolean
  defaultCollapsed: boolean
  wasStreamed: boolean
  hasLinkOrFootnoteDef: boolean
}

export interface StreamSegmentResult {
  blocks: RawStreamBlock[]
  freezeHalted: boolean
}

export type PreviousBlockRef = Pick<RawStreamBlock, 'key' | 'fingerprint' | 'frozen' | 'wasStreamed'>

export interface SegmentStreamOptions {
  streaming: boolean
  previousBlocks?: ReadonlyArray<PreviousBlockRef>
}

interface LineRecord {
  raw: string
  hasNewline: boolean
}

type BlockKind =
  | 'fenced_code'
  | 'indented_code'
  | 'list'
  | 'blockquote'
  | 'table'
  | 'heading'
  | 'hr'
  | 'def'
  | 'paragraph'

interface WorkingBlock {
  kind: BlockKind
  lines: string[]
  pendingBlankLines: string[]
  hasTrailingBlankLineAfter: boolean
  fenceChar?: '`' | '~'
  fenceLen?: number
  fenceClosed?: boolean
  hasLinkOrFootnoteDef: boolean
  nextBlockFirstLine?: LineRecord
}

const FENCE_OPEN_RE = /^[ ]{0,3}(`{3,}|~{3,})(.*)$/
const FENCE_CLOSE_RE = /^[ ]{0,3}(`{3,}|~{3,})[ \t]*$/
const ATX_HEADING_RE = /^[ ]{0,3}#{1,6}(?:[ \t]|$)/
const HR_RE = /^[ ]{0,3}(?:(?:\*[ \t]*){3,}|(?:-[ \t]*){3,}|(?:_[ \t]*){3,})$/
const BLOCKQUOTE_RE = /^[ ]{0,3}>/
const LIST_MARKER_RE = /^[ ]{0,3}(?:[-*+]|\d{1,9}[.)])[ \t]/
const LIST_START_OR_BARE_RE = /^[ \t]*(?:[-*+]|\d{1,9}[.)])(?:[ \t]|$)/
const INDENTED_RE = /^(?: {4}|\t)/
const LIST_CONT_INDENT_RE = /^(?: {2,}|\t)/
const TABLE_ROW_RE = /^[ \t]*\|/
const TABLE_DELIM_RE = /^[ \t]*\|?(?:[ \t]*:?-{1,}:?[ \t]*\|)+[ \t]*:?-{1,}:?[ \t]*\|?[ \t]*$/
const SETEXT_RE = /^[ \t]*(?:=+|-+)[ \t]*$/
const LINK_REF_DEF_RE = /^[ ]{0,3}\[(?!\^)([^\]\n]+)\]:[ \t]*(?:\S|$)/
const FOOTNOTE_DEF_RE = /^[ ]{0,3}\[\^([^\]\s\n]+)\]:/

const DANGEROUS_EARLY_FREEZE_CHARS = new Set(['-', '*', '+', '[', '=', ':'])

/**
 * Deterministic 64-bit FNV-1a fingerprint with source length suffix.
 */
export function computeBlockFingerprint(text: string): string {
  let h1 = 0x811c9dc5
  let h2 = 0x01000193
  for (let i = 0; i < text.length; i += 1) {
    const code = text.charCodeAt(i)
    h1 ^= code
    h1 = Math.imul(h1, 0x01000193) >>> 0
    h2 ^= code + (i & 0xff)
    h2 = Math.imul(h2, 0x85ebca6b) >>> 0
  }
  return `${h1.toString(16).padStart(8, '0')}${h2.toString(16).padStart(8, '0')}:${text.length}`
}

function splitLines(normalized: string): LineRecord[] {
  const result: LineRecord[] = []
  let start = 0
  for (let i = 0; i < normalized.length; i += 1) {
    if (normalized[i] === '\n') {
      result.push({ raw: normalized.slice(start, i), hasNewline: true })
      start = i + 1
    }
  }
  if (start < normalized.length) {
    result.push({ raw: normalized.slice(start), hasNewline: false })
  }
  return result
}

function isBlank(line: string): boolean {
  return /^[ \t]*$/.test(line)
}

function parseFenceOpen(line: string): { char: '`' | '~'; len: number } | null {
  const match = line.match(FENCE_OPEN_RE)
  if (!match) return null
  const fence = match[1]
  const info = match[2] ?? ''
  const char = fence[0] as '`' | '~'
  // CommonMark: backtick fence info strings cannot contain backticks.
  if (char === '`' && info.includes('`')) return null
  return { char, len: fence.length }
}

function isLinkOrFootnoteDef(line: string): boolean {
  return LINK_REF_DEF_RE.test(line) || FOOTNOTE_DEF_RE.test(line)
}

function createWorkingBlock(line: LineRecord): WorkingBlock {
  const raw = line.raw
  const fence = parseFenceOpen(raw)
  if (fence) {
    return {
      kind: 'fenced_code',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      fenceChar: fence.char,
      fenceLen: fence.len,
      fenceClosed: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  if (isLinkOrFootnoteDef(raw)) {
    return {
      kind: 'def',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: true,
    }
  }
  if (ATX_HEADING_RE.test(raw)) {
    return {
      kind: 'heading',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  if (HR_RE.test(raw)) {
    return {
      kind: 'hr',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  if (BLOCKQUOTE_RE.test(raw)) {
    return {
      kind: 'blockquote',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  if (LIST_MARKER_RE.test(raw)) {
    return {
      kind: 'list',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  if (INDENTED_RE.test(raw)) {
    return {
      kind: 'indented_code',
      lines: [raw],
      pendingBlankLines: [],
      hasTrailingBlankLineAfter: false,
      hasLinkOrFootnoteDef: false,
    }
  }
  return {
    kind: TABLE_ROW_RE.test(raw) ? 'table' : 'paragraph',
    lines: [raw],
    pendingBlankLines: [],
    hasTrailingBlankLineAfter: false,
    hasLinkOrFootnoteDef: false,
  }
}

function isDangerousLeadingChar(ch: string): boolean {
  if (!ch) return true
  if (/\s/.test(ch)) return true
  if (DANGEROUS_EARLY_FREEZE_CHARS.has(ch)) return true
  if (ch >= '0' && ch <= '9') return true
  return false
}

/**
 * Checks Rule #7 safety gates for freezing `block` given the following block's first line.
 */
function canSafelyFreezeBlock(
  block: WorkingBlock,
  isLastBlock: boolean,
  nextBlockIsLast: boolean,
): boolean {
  if (isLastBlock) return false
  if (block.kind === 'fenced_code' && !block.fenceClosed) return false

  const nextLine = block.nextBlockFirstLine
  if (!nextLine) return false

  // If the trailing block is still on its first incomplete line (no `\n`), enforce Rule #7 guards.
  if (nextBlockIsLast && !nextLine.hasNewline) {
    const raw = nextLine.raw
    const leading = raw[0] ?? ''

    // 5 continuation safety checks when separated by a blank line or starting continuation-prone constructs.
    if (LIST_START_OR_BARE_RE.test(raw)) return false
    if (INDENTED_RE.test(raw)) return false
    if (SETEXT_RE.test(raw)) return false
    if (TABLE_ROW_RE.test(raw)) return false
    if (BLOCKQUOTE_RE.test(raw)) return false

    // Leading character check: wait for newline or >= 16 chars if unsafe leading char.
    if (raw.length < 16 && isDangerousLeadingChar(leading)) {
      return false
    }
  }

  return true
}

function computeCodeLineCount(block: WorkingBlock): number {
  if (block.kind === 'fenced_code') {
    const fenceLines = block.fenceClosed ? 2 : 1
    return Math.max(0, block.lines.length - fenceLines)
  }
  if (block.kind === 'indented_code') {
    return block.lines.length
  }
  return block.lines.length
}

function buildWorkingBlocks(normalized: string, streaming: boolean): WorkingBlock[] {
  const lines = splitLines(normalized)
  const blocks: WorkingBlock[] = []
  let current: WorkingBlock | null = null

  for (let i = 0; i < lines.length; i += 1) {
    const line = lines[i]

    // 1. Inside an unclosed fenced code block: consume until matching closing fence.
    if (current && current.kind === 'fenced_code' && !current.fenceClosed) {
      current.lines.push(line.raw)
      const closeMatch = line.raw.match(FENCE_CLOSE_RE)
      if (
        closeMatch &&
        closeMatch[1][0] === current.fenceChar &&
        closeMatch[1].length >= (current.fenceLen ?? 3)
      ) {
        // Freeze judgment only trusts complete closing fence lines while streaming.
        if (line.hasNewline || !streaming) {
          current.fenceClosed = true
        }
      }
      continue
    }

    // 2. Immediately after a closed fenced code block: blank lines trail, non-blank starts new block.
    if (current && current.kind === 'fenced_code' && current.fenceClosed) {
      if (isBlank(line.raw)) {
        current.hasTrailingBlankLineAfter = true
        continue
      }
      current.nextBlockFirstLine = line
      blocks.push(current)
      current = createWorkingBlock(line)
      continue
    }

    // 3. Blank line outside fenced code block.
    if (isBlank(line.raw)) {
      if (current) {
        current.hasTrailingBlankLineAfter = true
        current.pendingBlankLines.push(line.raw)
      }
      continue
    }

    // 4. Non-blank line after at least one blank line: check structural continuation.
    if (current && current.hasTrailingBlankLineAfter) {
      if (
        current.kind === 'list' &&
        (LIST_MARKER_RE.test(line.raw) || LIST_CONT_INDENT_RE.test(line.raw))
      ) {
        current.lines.push(...current.pendingBlankLines, line.raw)
        current.pendingBlankLines = []
        current.hasTrailingBlankLineAfter = false
        if (isLinkOrFootnoteDef(line.raw)) current.hasLinkOrFootnoteDef = true
        continue
      }
      if (current.kind === 'indented_code' && INDENTED_RE.test(line.raw)) {
        current.lines.push(...current.pendingBlankLines, line.raw)
        current.pendingBlankLines = []
        current.hasTrailingBlankLineAfter = false
        continue
      }

      current.nextBlockFirstLine = line
      blocks.push(current)
      current = createWorkingBlock(line)
      continue
    }

    // 5. Adjacent non-blank line (no blank line separator).
    if (current) {
      if (current.kind === 'heading' || current.kind === 'hr') {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (parseFenceOpen(line.raw)) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (ATX_HEADING_RE.test(line.raw)) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (
        BLOCKQUOTE_RE.test(line.raw) &&
        current.kind !== 'blockquote' &&
        current.kind !== 'list'
      ) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (
        LIST_MARKER_RE.test(line.raw) &&
        current.kind !== 'list' &&
        current.kind !== 'blockquote'
      ) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (current.kind === 'def' && isLinkOrFootnoteDef(line.raw)) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }
      if (current.kind === 'paragraph' && isLinkOrFootnoteDef(line.raw)) {
        current.nextBlockFirstLine = line
        blocks.push(current)
        current = createWorkingBlock(line)
        continue
      }

      if (current.kind === 'paragraph' && TABLE_DELIM_RE.test(line.raw)) {
        current.kind = 'table'
      }
      if (isLinkOrFootnoteDef(line.raw)) {
        current.hasLinkOrFootnoteDef = true
      }
      current.lines.push(line.raw)
      continue
    }

    // 6. Start the first block.
    current = createWorkingBlock(line)
  }

  if (current) {
    blocks.push(current)
  }

  return blocks
}

/**
 * Segment Markdown text into deterministic blocks with streaming freeze judgments.
 */
export function segmentStreamingMarkdown(
  source: string,
  options: SegmentStreamOptions,
): StreamSegmentResult {
  if (!source) {
    return { blocks: [], freezeHalted: false }
  }

  const normalized = source.replace(/\r\n?/g, '\n')
  const working = buildWorkingBlocks(normalized, options.streaming)
  if (working.length === 0) {
    return { blocks: [], freezeHalted: false }
  }

  const prevList = options.previousBlocks ?? []
  const usedPrevIndices = new Set<number>()
  const fingerprintCounts = new Map<string, number>()
  let freezeHalted = false

  const resultBlocks: RawStreamBlock[] = working.map((wb, idx) => {
    const text = wb.lines.join('\n')
    const fingerprint = computeBlockFingerprint(text)
    const occ = fingerprintCounts.get(fingerprint) ?? 0
    fingerprintCounts.set(fingerprint, occ + 1)

    if (wb.hasLinkOrFootnoteDef) {
      freezeHalted = true
    }

    // Try preserving key & streaming ancestry from previousBlocks (same index first, then unused fingerprint match).
    let matchedPrev: PreviousBlockRef | undefined
    const directPrev = prevList[idx]
    if (directPrev && !usedPrevIndices.has(idx) && directPrev.fingerprint === fingerprint) {
      matchedPrev = directPrev
      usedPrevIndices.add(idx)
    } else {
      for (let pIdx = 0; pIdx < prevList.length; pIdx += 1) {
        if (!usedPrevIndices.has(pIdx) && prevList[pIdx].fingerprint === fingerprint) {
          matchedPrev = prevList[pIdx]
          usedPrevIndices.add(pIdx)
          break
        }
      }
    }

    const isCodeBlock = wb.kind === 'fenced_code' || wb.kind === 'indented_code'
    const lineCount = isCodeBlock ? computeCodeLineCount(wb) : wb.lines.length

    let frozen: boolean
    if (!options.streaming) {
      frozen = true
    } else if (matchedPrev?.frozen) {
      // Rule #8: Never retroactively unfreeze an already-frozen block during streaming.
      frozen = true
    } else if (freezeHalted) {
      frozen = false
    } else {
      const isLastBlock = idx === working.length - 1
      const nextBlockIsLast = idx === working.length - 2
      frozen = canSafelyFreezeBlock(wb, isLastBlock, nextBlockIsLast)
    }

    const wasStreamed = options.streaming ? true : Boolean(matchedPrev?.wasStreamed)
    const key = matchedPrev?.key ?? `md-blk-${occ}-${fingerprint}`

    return {
      key,
      text,
      frozen,
      fingerprint,
      isCodeBlock,
      lineCount,
      autoCollapse: false,
      defaultCollapsed: !options.streaming && !wasStreamed && isCodeBlock && lineCount > 40,
      wasStreamed,
      hasLinkOrFootnoteDef: wb.hasLinkOrFootnoteDef,
    }
  })

  return {
    blocks: resultBlocks,
    freezeHalted,
  }
}

/**
 * End-of-stream finalization: full re-segmentation preserving matched fingerprints/keys.
 */
export function finalizeSegmentBlocks(
  fullText: string,
  previousBlocks?: ReadonlyArray<PreviousBlockRef>,
): StreamSegmentResult {
  return segmentStreamingMarkdown(fullText, {
    streaming: false,
    previousBlocks,
  })
}
