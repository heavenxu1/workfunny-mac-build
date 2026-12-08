import type { AssistantTurnBlock, ChatMessage, SubagentRun, ToolTrace } from '@/bridge/types'

function snapshotLegacyBlocks(msg: ChatMessage): AssistantTurnBlock[] {
  const blocks: AssistantTurnBlock[] = []
  if (msg.subagents && msg.subagents.length > 0) {
    blocks.push({ kind: 'subagents', id: `${msg.id}_blk_sub`, subagents: [...msg.subagents] })
  }
  if (msg.toolTraces && msg.toolTraces.length > 0) {
    blocks.push({ kind: 'tools', id: `${msg.id}_blk_tools`, traces: [...msg.toolTraces] })
  }
  if (msg.content) {
    blocks.push({ kind: 'text', id: `${msg.id}_blk_txt`, content: msg.content })
  }
  return blocks
}

function getEditableBlocks(msg: ChatMessage): AssistantTurnBlock[] {
  return Array.isArray(msg.blocks) && msg.blocks.length > 0
    ? [...msg.blocks]
    : snapshotLegacyBlocks(msg)
}

function sealActiveThinkingInList(blocks: AssistantTurnBlock[], nowMs: number): boolean {
  let changed = false
  for (let i = 0; i < blocks.length; i += 1) {
    const blk = blocks[i]
    if (blk.kind === 'thinking' && blk.active) {
      const durationMs =
        blk.durationMs ??
        (typeof blk.startedAt === 'number' ? Math.max(0, nowMs - blk.startedAt) : undefined)
      blocks[i] = {
        ...blk,
        active: false,
        durationMs,
      }
      changed = true
    }
  }
  return changed
}

/**
 * Seals any in-flight `thinking` blocks on `msg` and records their elapsed duration.
 */
export function finalizeActiveThinkingBlocks(msg: ChatMessage, nowMs = Date.now()): void {
  if (!Array.isArray(msg.blocks) || msg.blocks.length === 0) return
  const next = [...msg.blocks]
  if (sealActiveThinkingInList(next, nowMs)) {
    msg.blocks = next
  }
}

/**
 * Returns true if `msg` currently has an active in-flight `thinking` block.
 */
export function hasActiveThinkingBlock(msg: ChatMessage): boolean {
  if (!Array.isArray(msg.blocks) || msg.blocks.length === 0) return false
  return msg.blocks.some((b) => b.kind === 'thinking' && Boolean(b.active))
}

/**
 * Appends streamed reasoning/thinking chunks (`chat.reasoning`) to the chronological `msg.blocks` timeline.
 */
export function appendReasoningToTurn(
  msg: ChatMessage,
  chunk: string,
  nowMs = Date.now(),
): void {
  if (!chunk) return
  const blocks = getEditableBlocks(msg)
  const last = blocks[blocks.length - 1]

  if (last && last.kind === 'thinking' && last.active !== false) {
    blocks[blocks.length - 1] = {
      ...last,
      content: last.content + chunk,
      active: true,
    }
    msg.blocks = blocks
    return
  }

  const strippedLead = chunk.replace(/^(?:\r?\n)+/, '')
  if (!strippedLead) {
    return
  }

  sealActiveThinkingInList(blocks, nowMs)
  blocks.push({
    kind: 'thinking',
    id: `${msg.id}_blk_${blocks.length}`,
    content: strippedLead,
    startedAt: nowMs,
    active: true,
  })
  msg.blocks = blocks
}

/**
 * Appends streamed or historical text to an assistant message while maintaining:
 * 1. Chronological `msg.blocks` (so tools & thinking stay interleaved between Step 1 text and Step 2 text
 *    instead of shoving Step 1 text downward on screen).
 * 2. Clean `\n\n` step separation in `msg.content` whenever a new text block starts after a
 *    tool/subagent step, preventing Step 2 Markdown headings/lists from gluing onto Step 1's last line.
 */
export function appendTextToTurn(msg: ChatMessage, chunk: string, nowMs = Date.now()): void {
  if (!chunk) return
  const blocks = getEditableBlocks(msg)
  const last = blocks[blocks.length - 1]

  if (last && last.kind === 'text') {
    last.content += chunk
    msg.content = (msg.content || '') + chunk
    msg.blocks = blocks
    return
  }

  const hadPriorText = Boolean(msg.content)
  if (!hadPriorText) {
    // Ignore pure leading line-breaks after thinking/tools until visible characters arrive
    if (blocks.length > 0 && /^(?:\r?\n)+$/.test(chunk)) {
      return
    }
    sealActiveThinkingInList(blocks, nowMs)
    msg.content = chunk
    blocks.push({
      kind: 'text',
      id: `${msg.id}_blk_${blocks.length}`,
      content: chunk,
    })
    msg.blocks = blocks
    return
  }

  // Starting a new text block after tools/subagents/thinking when earlier text already exists:
  // wait until non-newline content arrives so pure "\n" chunks don't create empty blocks,
  // then guarantee a blank-line boundary in msg.content.
  const stripped = chunk.replace(/^(?:\r?\n)+/, '')
  if (!stripped) {
    return
  }
  sealActiveThinkingInList(blocks, nowMs)
  const sep = msg.content.endsWith('\n\n')
    ? ''
    : msg.content.endsWith('\n')
      ? '\n'
      : '\n\n'
  msg.content = `${msg.content}${sep}${stripped}`
  blocks.push({
    kind: 'text',
    id: `${msg.id}_blk_${blocks.length}`,
    content: stripped,
  })
  msg.blocks = blocks
}

/**
 * Appends a tool trace to both `msg.toolTraces` (flat list) and the chronological `msg.blocks` timeline.
 */
export function appendToolTraceToTurn(
  msg: ChatMessage,
  trace: ToolTrace,
  nowMs = Date.now(),
): void {
  const existingTraces = msg.toolTraces ?? []
  if (existingTraces.some((t) => t.id === trace.id || (t.callId && t.callId === trace.callId))) {
    return
  }
  const blocks = getEditableBlocks(msg)
  sealActiveThinkingInList(blocks, nowMs)
  msg.toolTraces = [...existingTraces, trace]

  const last = blocks[blocks.length - 1]
  if (last && last.kind === 'tools') {
    last.traces = [...last.traces, trace]
  } else {
    blocks.push({
      kind: 'tools',
      id: `${msg.id}_blk_${blocks.length}`,
      traces: [trace],
    })
  }
  msg.blocks = blocks
}

/**
 * Appends a subagent run to both `msg.subagents` (flat list) and the chronological `msg.blocks` timeline.
 */
export function appendSubagentToTurn(
  msg: ChatMessage,
  sub: SubagentRun,
  nowMs = Date.now(),
): void {
  const existingSubs = msg.subagents ?? []
  if (existingSubs.some((s) => s.id === sub.id)) return
  const blocks = getEditableBlocks(msg)
  sealActiveThinkingInList(blocks, nowMs)
  msg.subagents = [...existingSubs, sub]

  const last = blocks[blocks.length - 1]
  if (last && last.kind === 'subagents') {
    last.subagents = [...last.subagents, sub]
  } else {
    blocks.push({
      kind: 'subagents',
      id: `${msg.id}_blk_${blocks.length}`,
      subagents: [sub],
    })
  }
  msg.blocks = blocks
}

/**
 * Resolves the renderable block list for any assistant message, seamlessly supporting both
 * interleaved `msg.blocks` messages and legacy flat messages constructed in unit tests.
 */
export function resolveTurnBlocks(msg: ChatMessage): AssistantTurnBlock[] {
  if (Array.isArray(msg.blocks) && msg.blocks.length > 0) {
    return msg.blocks
  }
  return snapshotLegacyBlocks(msg)
}
