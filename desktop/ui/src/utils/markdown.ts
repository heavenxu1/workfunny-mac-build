import {
  extractDocumentLinks,
  highlightCodeLines,
  isSafeHref,
  isSafeInlineImageDataUri,
  renderMarkdownBlock,
  renderMarkdownDocument,
  sanitizeCodeHtml,
  sanitizeMarkdownHtml,
  type MarkedLinksMap,
} from './markdown/blockHighlighter.ts'
import {
  computeBlockFingerprint,
  finalizeSegmentBlocks,
  segmentStreamingMarkdown,
} from './markdown/streamSegmenter.ts'
import {
  escapeFrozenOrFinal,
  repairStreamingTail,
  TAIL_REMEND_STEP_ORDER,
} from './markdown/tailRemend.ts'

export {
  computeBlockFingerprint,
  escapeFrozenOrFinal,
  finalizeSegmentBlocks,
  highlightCodeLines,
  isSafeHref,
  isSafeInlineImageDataUri,
  repairStreamingTail,
  sanitizeCodeHtml,
  sanitizeMarkdownHtml,
  segmentStreamingMarkdown,
  TAIL_REMEND_STEP_ORDER,
}

export interface MarkdownSegment {
  key: string
  text: string
  html: string
  frozen: boolean
  fingerprint: string
  isCodeBlock: boolean
  lineCount: number
  autoCollapse: boolean
  defaultCollapsed: boolean
  wasStreamed: boolean
}

export interface RenderStreamingMarkdownOptions {
  streaming: boolean
  previousSegments?: ReadonlyArray<MarkdownSegment>
}

export interface RenderStreamingMarkdownResult {
  segments: MarkdownSegment[]
  freezeHalted: boolean
}

export function renderMarkdown(source: string): string {
  return renderMarkdownDocument(source)
}

/**
 * Segment and render Markdown incrementally for streaming or statically for finalized messages.
 */
export function renderStreamingMarkdown(
  source: string,
  options: RenderStreamingMarkdownOptions,
): RenderStreamingMarkdownResult {
  if (!source) {
    return { segments: [], freezeHalted: false }
  }

  const { blocks, freezeHalted } = segmentStreamingMarkdown(source, {
    streaming: options.streaming,
    previousBlocks: options.previousSegments,
  })

  if (blocks.length === 0) {
    return { segments: [], freezeHalted }
  }

  const prevByKey = new Map<string, MarkdownSegment>()
  if (options.previousSegments) {
    for (const seg of options.previousSegments) {
      prevByKey.set(seg.key, seg)
    }
  }

  let docLinks: MarkedLinksMap | undefined
  let hasDocLinks = false
  if (!options.streaming) {
    docLinks = extractDocumentLinks(source)
    hasDocLinks = Object.keys(docLinks).length > 0
  }

  const segments: MarkdownSegment[] = blocks.map((block, idx) => {
    const isLastBlock = idx === blocks.length - 1
    const prev = prevByKey.get(block.key)

    let html: string
    if (
      prev &&
      prev.frozen &&
      prev.fingerprint === block.fingerprint &&
      (options.streaming || !hasDocLinks)
    ) {
      html = prev.html
    } else {
      const prepared =
        options.streaming && isLastBlock && !block.frozen
          ? repairStreamingTail(block.text, { isCodeBlock: block.isCodeBlock })
          : escapeFrozenOrFinal(block.text, { isCodeBlock: block.isCodeBlock })
      html = renderMarkdownBlock(prepared, !options.streaming && hasDocLinks ? docLinks : undefined)
    }

    return {
      key: block.key,
      text: block.text,
      html,
      frozen: block.frozen,
      fingerprint: block.fingerprint,
      isCodeBlock: block.isCodeBlock,
      lineCount: block.lineCount,
      autoCollapse: block.autoCollapse,
      defaultCollapsed: block.defaultCollapsed,
      wasStreamed: block.wasStreamed,
    }
  })

  return {
    segments,
    freezeHalted,
  }
}

/**
 * End-of-stream full document re-parse preserving unchanged frozen segment keys & HTML.
 */
export function finalizeStreamBlocks(
  fullText: string,
  previousSegments?: ReadonlyArray<MarkdownSegment>,
): RenderStreamingMarkdownResult {
  return renderStreamingMarkdown(fullText, {
    streaming: false,
    previousSegments,
  })
}
