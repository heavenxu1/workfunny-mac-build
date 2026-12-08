export const MAX_COMMAND_HISTORY_ENTRIES = 1000
export const MAX_COMMAND_HISTORY_BYTES = 16 * 1024 * 1024
export const MAX_PENDING_OSC_BYTES = 64 * 1024

export type Osc633CommandCode = 'A' | 'B' | 'C' | 'D' | 'E' | 'P'

export type TerminalPhase = 'idle' | 'prompt' | 'input' | 'running'

export type CommandExecutionStatus = 'pending' | 'running' | 'completed'

export interface Osc633PromptStartEvent {
  type: 'A'
  raw: string
}

export interface Osc633CommandStartEvent {
  type: 'B'
  raw: string
}

export interface Osc633PreExecEvent {
  type: 'C'
  raw: string
}

export interface Osc633CommandFinishedEvent {
  type: 'D'
  exitCode: number | null
  nonce?: string
  raw: string
}

export interface Osc633CommandLineEvent {
  type: 'E'
  commandLine: string
  nonce?: string
  raw: string
}

export interface Osc633PropertyEvent {
  type: 'P'
  key: string
  value: string
  raw: string
}

export type Osc633Event =
  | Osc633PromptStartEvent
  | Osc633CommandStartEvent
  | Osc633PreExecEvent
  | Osc633CommandFinishedEvent
  | Osc633CommandLineEvent
  | Osc633PropertyEvent

export interface Osc633RejectedEvent {
  type: 'D' | 'E' | 'UNKNOWN'
  reason: 'missing_nonce' | 'nonce_mismatch' | 'malformed'
  raw: string
  providedNonce?: string
}

export type Osc633ParseResult =
  | { accepted: true; event: Osc633Event }
  | { accepted: false; rejected: Osc633RejectedEvent }

export type Osc633StreamSegment =
  | { kind: 'text'; text: string }
  | { kind: 'event'; event: Osc633Event }

export interface Osc633FeedResult {
  events: Osc633Event[]
  rejectedEvents: Osc633RejectedEvent[]
  visibleText: string
  segments: Osc633StreamSegment[]
}

export interface TerminalCommandEntry {
  id: number
  commandLine: string
  cwd: string
  status: CommandExecutionStatus
  exitCode: number | null
  startedAt: number
  finishedAt: number | null
  output: string
  byteLength: number
  truncated: boolean
}

export interface Osc633TrackerOptions {
  expectedNonce?: string
  maxEntries?: number
  maxTotalBytes?: number
  now?: () => number
}

export interface Osc633TrackerSnapshot {
  phase: TerminalPhase
  cwd: string
  lastExitCode: number | null
  commands: readonly TerminalCommandEntry[]
  activeCommand: TerminalCommandEntry | null
  totalBytes: number
  maxEntries: number
  maxTotalBytes: number
  rejectedCount: number
  evictedCount: number
}

const textEncoder = new TextEncoder()

export function utf8ByteLength(text: string): number {
  if (!text) return 0
  return textEncoder.encode(text).byteLength
}

/**
 * Truncates text from the front (head) so its UTF-8 byte length does not exceed maxBytes,
 * retaining the most recent tail and avoiding broken UTF-16 surrogate pairs.
 */
function sliceTailToMaxBytes(text: string, maxBytes: number): string {
  if (maxBytes <= 0 || !text) return ''
  if (utf8ByteLength(text) <= maxBytes) return text

  // Binary search the smallest start index whose suffix fits within maxBytes
  let low = 0
  let high = text.length
  while (low < high) {
    const mid = (low + high) >>> 1
    const slice = text.slice(mid)
    if (utf8ByteLength(slice) <= maxBytes) {
      high = mid
    } else {
      low = mid + 1
    }
  }

  let start = low
  if (start < text.length) {
    const code = text.charCodeAt(start)
    // Avoid splitting a UTF-16 surrogate pair
    if (code >= 0xdc00 && code <= 0xdfff) {
      start += 1
    }
  }
  return text.slice(start)
}

/**
 * Truncates text from the end (prefix) so its UTF-8 byte length does not exceed maxBytes.
 */
function sliceHeadToMaxBytes(text: string, maxBytes: number): string {
  if (maxBytes <= 0 || !text) return ''
  if (utf8ByteLength(text) <= maxBytes) return text

  let low = 0
  let high = text.length
  while (low < high) {
    const mid = (low + high + 1) >>> 1
    const slice = text.slice(0, mid)
    if (utf8ByteLength(slice) <= maxBytes) {
      low = mid
    } else {
      high = mid - 1
    }
  }

  let end = low
  if (end > 0) {
    const prev = text.charCodeAt(end - 1)
    if (prev >= 0xd800 && prev <= 0xdbff) {
      end -= 1
    }
  }
  return text.slice(0, end)
}

/**
 * Decodes VS Code / ConPTY OSC 633 escapes (\xHH and \\).
 */
export function unescapeOsc633Value(raw: string): string {
  if (!raw || !raw.includes('\\')) return raw
  return raw.replace(/\\(?:x([0-9a-fA-F]{2})|\\)/g, (_match, hex: string | undefined) => {
    if (hex !== undefined) {
      return String.fromCharCode(Number.parseInt(hex, 16))
    }
    return '\\'
  })
}

/**
 * Constant-time nonce verification helper.
 * When expectedNonce is non-empty, providedNonce must match identically.
 * When expectedNonce is empty/undefined, nonce checking is disabled and returns true.
 */
export function verifyOsc633Nonce(
  providedNonce: string | undefined | null,
  expectedNonce: string | undefined | null,
): boolean {
  if (!expectedNonce) {
    return true
  }
  if (typeof providedNonce !== 'string' || providedNonce.length === 0) {
    return false
  }
  const lenA = expectedNonce.length
  const lenB = providedNonce.length
  const maxLen = Math.max(lenA, lenB)
  let diff = lenA ^ lenB
  for (let i = 0; i < maxLen; i += 1) {
    const codeA = i < lenA ? expectedNonce.charCodeAt(i) : 0
    const codeB = i < lenB ? providedNonce.charCodeAt(i) : 0
    diff |= codeA ^ codeB
  }
  return diff === 0
}

/**
 * Strips VT CSI / OSC / single-char ESC sequences for readable plain-text command output previews.
 */
export function stripVtControlSequences(text: string): string {
  if (!text) return ''
  return text
    .replace(/\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '')
    .replace(/\x9d[^\x9c]*\x9c/g, '')
    .replace(/(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]/g, '')
    .replace(/\x1b[@-Z\\^_]/g, '')
}

/**
 * Stateful streaming VT control-sequence stripper that handles CSI/OSC sequences
 * split across arbitrary chunk boundaries.
 */
class VtStreamStripper {
  private state: 'normal' | 'esc' | 'csi' | 'osc' | 'osc_esc' = 'normal'
  private controlLen = 0

  public reset(): void {
    this.state = 'normal'
    this.controlLen = 0
  }

  public feed(chunk: string): string {
    if (!chunk) return ''
    let out = ''

    for (let i = 0; i < chunk.length; i += 1) {
      const ch = chunk[i]
      const code = ch.charCodeAt(0)

      switch (this.state) {
        case 'normal':
          if (code === 0x1b) {
            this.state = 'esc'
            this.controlLen = 1
          } else if (code === 0x9b) {
            this.state = 'csi'
            this.controlLen = 1
          } else if (code === 0x9d) {
            this.state = 'osc'
            this.controlLen = 1
          } else {
            out += ch
          }
          break

        case 'esc':
          this.controlLen += 1
          if (ch === '[') {
            this.state = 'csi'
          } else if (ch === ']') {
            this.state = 'osc'
          } else if (code >= 0x20 && code <= 0x2f && this.controlLen < 16) {
            // nF escape sequence continues
          } else {
            this.state = 'normal'
            this.controlLen = 0
          }
          break

        case 'csi':
          this.controlLen += 1
          if (code === 0x1b) {
            this.state = 'esc'
            this.controlLen = 1
          } else if (code >= 0x40 && code <= 0x7e) {
            this.state = 'normal'
            this.controlLen = 0
          } else if (this.controlLen > 256) {
            this.state = 'normal'
            this.controlLen = 0
          }
          break

        case 'osc':
          this.controlLen += 1
          if (code === 0x07 || code === 0x9c) {
            this.state = 'normal'
            this.controlLen = 0
          } else if (code === 0x1b) {
            this.state = 'osc_esc'
          } else if (this.controlLen > MAX_PENDING_OSC_BYTES) {
            this.state = 'normal'
            this.controlLen = 0
          }
          break

        case 'osc_esc':
          if (ch === '\\') {
            this.state = 'normal'
            this.controlLen = 0
          } else {
            this.state = 'esc'
            this.controlLen = 1
            i -= 1
          }
          break
      }
    }

    return out
  }
}

export function parseOsc633Payload(
  payload: string,
  expectedNonce?: string,
): Osc633ParseResult {
  if (!payload) {
    return {
      accepted: false,
      rejected: { type: 'UNKNOWN', reason: 'malformed', raw: payload },
    }
  }

  const parts = payload.split(';')
  const code = parts[0]

  switch (code) {
    case 'A':
      return { accepted: true, event: { type: 'A', raw: payload } }

    case 'B':
      return { accepted: true, event: { type: 'B', raw: payload } }

    case 'C':
      return { accepted: true, event: { type: 'C', raw: payload } }

    case 'D': {
      // Format: D or D;<exitCode> or D;<exitCode>;<nonce>
      const rawExit = parts.length >= 2 ? parts[1].trim() : ''
      const providedNonce = parts.length >= 3 ? parts.slice(2).join(';') : undefined

      if (expectedNonce) {
        if (!providedNonce) {
          return {
            accepted: false,
            rejected: { type: 'D', reason: 'missing_nonce', raw: payload },
          }
        }
        if (!verifyOsc633Nonce(providedNonce, expectedNonce)) {
          return {
            accepted: false,
            rejected: {
              type: 'D',
              reason: 'nonce_mismatch',
              raw: payload,
              providedNonce,
            },
          }
        }
      }

      let exitCode: number | null = null
      if (rawExit.length > 0 && /^-?\d+$/.test(rawExit)) {
        const parsed = Number.parseInt(rawExit, 10)
        if (Number.isSafeInteger(parsed)) {
          exitCode = parsed
        }
      }

      return {
        accepted: true,
        event: {
          type: 'D',
          exitCode,
          ...(providedNonce !== undefined ? { nonce: providedNonce } : {}),
          raw: payload,
        },
      }
    }

    case 'E': {
      // Format: E;<commandLine>[;<nonce>]
      if (parts.length < 2) {
        return {
          accepted: false,
          rejected: { type: 'E', reason: 'malformed', raw: payload },
        }
      }

      let rawCommand: string
      let providedNonce: string | undefined

      if (expectedNonce) {
        if (parts.length < 3) {
          return {
            accepted: false,
            rejected: { type: 'E', reason: 'missing_nonce', raw: payload },
          }
        }
        providedNonce = parts[parts.length - 1]
        if (!providedNonce) {
          return {
            accepted: false,
            rejected: { type: 'E', reason: 'missing_nonce', raw: payload },
          }
        }
        if (!verifyOsc633Nonce(providedNonce, expectedNonce)) {
          return {
            accepted: false,
            rejected: {
              type: 'E',
              reason: 'nonce_mismatch',
              raw: payload,
              providedNonce,
            },
          }
        }
        rawCommand = parts.slice(1, -1).join(';')
      } else if (parts.length >= 3) {
        providedNonce = parts[parts.length - 1]
        rawCommand = parts.slice(1, -1).join(';')
      } else {
        rawCommand = parts[1]
      }

      return {
        accepted: true,
        event: {
          type: 'E',
          commandLine: unescapeOsc633Value(rawCommand),
          ...(providedNonce !== undefined ? { nonce: providedNonce } : {}),
          raw: payload,
        },
      }
    }

    case 'P': {
      const rest = parts.slice(1).join(';')
      const eqIdx = rest.indexOf('=')
      if (eqIdx <= 0) {
        return {
          accepted: false,
          rejected: { type: 'UNKNOWN', reason: 'malformed', raw: payload },
        }
      }
      const key = rest.slice(0, eqIdx)
      const value = unescapeOsc633Value(rest.slice(eqIdx + 1))
      return {
        accepted: true,
        event: { type: 'P', key, value, raw: payload },
      }
    }

    default:
      return {
        accepted: false,
        rejected: { type: 'UNKNOWN', reason: 'malformed', raw: payload },
      }
  }
}

const OSC_633_7BIT_PREFIX = '\x1b]633;'
const OSC_633_8BIT_PREFIX = '\x9d633;'

function matchOscPrefixStatus(slice: string): 'full' | 'partial' | 'none' {
  if (slice.startsWith(OSC_633_7BIT_PREFIX) || slice.startsWith(OSC_633_8BIT_PREFIX)) {
    return 'full'
  }
  if (
    slice.length < OSC_633_7BIT_PREFIX.length &&
    OSC_633_7BIT_PREFIX.startsWith(slice)
  ) {
    return 'partial'
  }
  if (
    slice.length < OSC_633_8BIT_PREFIX.length &&
    OSC_633_8BIT_PREFIX.startsWith(slice)
  ) {
    return 'partial'
  }
  return 'none'
}

export class Osc633StreamParser {
  private expectedNonce: string | undefined
  private pendingPrefix = ''
  private inOsc633 = false
  private oscBuffer = ''
  private pendingEscInOsc = false
  private readonly maxOscBytes: number

  constructor(options: { expectedNonce?: string; maxOscBytes?: number } = {}) {
    this.expectedNonce = options.expectedNonce || undefined
    this.maxOscBytes = options.maxOscBytes ?? MAX_PENDING_OSC_BYTES
  }

  public setExpectedNonce(nonce: string | undefined): void {
    this.expectedNonce = nonce || undefined
  }

  public getExpectedNonce(): string | undefined {
    return this.expectedNonce
  }

  public reset(): void {
    this.pendingPrefix = ''
    this.inOsc633 = false
    this.oscBuffer = ''
    this.pendingEscInOsc = false
  }

  public flush(): string {
    const leftover = this.pendingPrefix
    this.pendingPrefix = ''
    if (this.inOsc633) {
      this.inOsc633 = false
      this.oscBuffer = ''
      this.pendingEscInOsc = false
    }
    return leftover
  }

  public feed(chunk: string): Osc633FeedResult {
    const events: Osc633Event[] = []
    const rejectedEvents: Osc633RejectedEvent[] = []
    const segments: Osc633StreamSegment[] = []
    let visibleText = ''

    const appendText = (text: string): void => {
      if (!text) return
      visibleText += text
      const last = segments[segments.length - 1]
      if (last && last.kind === 'text') {
        last.text += text
      } else {
        segments.push({ kind: 'text', text })
      }
    }

    if (!chunk) {
      return { events, rejectedEvents, visibleText, segments }
    }

    let data = this.pendingPrefix ? this.pendingPrefix + chunk : chunk
    this.pendingPrefix = ''
    let cursor = 0

    while (cursor < data.length) {
      if (this.inOsc633) {
        if (this.pendingEscInOsc) {
          this.pendingEscInOsc = false
          if (data[cursor] === '\\') {
            this.finalizeOscPayload(events, rejectedEvents, segments)
            cursor += 1
            continue
          }
          // Unterminated OSC aborted by a new ESC sequence: rewind to re-scan ESC
          this.inOsc633 = false
          this.oscBuffer = ''
          data = '\x1b' + data.slice(cursor)
          cursor = 0
          continue
        }

        const nextBel = data.indexOf('\x07', cursor)
        const nextC1St = data.indexOf('\x9c', cursor)
        const nextEsc = data.indexOf('\x1b', cursor)

        let stopIdx = -1
        let stopType: 'bel' | 'c1st' | 'esc' | null = null

        if (nextBel !== -1 && (stopIdx === -1 || nextBel < stopIdx)) {
          stopIdx = nextBel
          stopType = 'bel'
        }
        if (nextC1St !== -1 && (stopIdx === -1 || nextC1St < stopIdx)) {
          stopIdx = nextC1St
          stopType = 'c1st'
        }
        if (nextEsc !== -1 && (stopIdx === -1 || nextEsc < stopIdx)) {
          stopIdx = nextEsc
          stopType = 'esc'
        }

        if (stopIdx === -1) {
          const segment = data.slice(cursor)
          if (this.oscBuffer.length + segment.length > this.maxOscBytes) {
            // Abort oversized unterminated OSC 633 to prevent unbounded memory growth
            this.inOsc633 = false
            this.oscBuffer = ''
            this.pendingEscInOsc = false
          } else {
            this.oscBuffer += segment
          }
          cursor = data.length
          break
        }

        const segment = data.slice(cursor, stopIdx)
        if (this.oscBuffer.length + segment.length > this.maxOscBytes) {
          this.inOsc633 = false
          this.oscBuffer = ''
          this.pendingEscInOsc = false
          cursor = stopIdx + 1
          continue
        }
        this.oscBuffer += segment

        if (stopType === 'bel' || stopType === 'c1st') {
          this.finalizeOscPayload(events, rejectedEvents, segments)
          cursor = stopIdx + 1
          continue
        }

        // stopType === 'esc'
        if (stopIdx + 1 >= data.length) {
          this.pendingEscInOsc = true
          cursor = data.length
          break
        }
        if (data[stopIdx + 1] === '\\') {
          this.finalizeOscPayload(events, rejectedEvents, segments)
          cursor = stopIdx + 2
          continue
        }

        // Unclosed OSC interrupted by another ESC sequence
        this.inOsc633 = false
        this.oscBuffer = ''
        cursor = stopIdx
        continue
      }

      // Normal state: scan for ESC (0x1b) or C1 OSC (0x9d)
      const nextEsc = data.indexOf('\x1b', cursor)
      const nextC1Osc = data.indexOf('\x9d', cursor)

      let ctlIdx = -1
      if (nextEsc !== -1 && (ctlIdx === -1 || nextEsc < ctlIdx)) {
        ctlIdx = nextEsc
      }
      if (nextC1Osc !== -1 && (ctlIdx === -1 || nextC1Osc < ctlIdx)) {
        ctlIdx = nextC1Osc
      }

      if (ctlIdx === -1) {
        appendText(data.slice(cursor))
        cursor = data.length
        break
      }

      if (ctlIdx > cursor) {
        appendText(data.slice(cursor, ctlIdx))
      }

      const remaining = data.slice(ctlIdx)
      const status = matchOscPrefixStatus(remaining)

      if (status === 'full') {
        const prefixLen = remaining.startsWith(OSC_633_7BIT_PREFIX)
          ? OSC_633_7BIT_PREFIX.length
          : OSC_633_8BIT_PREFIX.length
        this.inOsc633 = true
        this.oscBuffer = ''
        this.pendingEscInOsc = false
        cursor = ctlIdx + prefixLen
        continue
      }

      if (status === 'partial') {
        this.pendingPrefix = remaining
        cursor = data.length
        break
      }

      // Not OSC 633 (e.g. CSI \x1b[... or OSC 0 \x1b]0;...), emit the control char and advance
      appendText(data[ctlIdx])
      cursor = ctlIdx + 1
    }

    return { events, rejectedEvents, visibleText, segments }
  }

  private finalizeOscPayload(
    events: Osc633Event[],
    rejectedEvents: Osc633RejectedEvent[],
    segments: Osc633StreamSegment[],
  ): void {
    const payload = this.oscBuffer
    this.inOsc633 = false
    this.oscBuffer = ''
    this.pendingEscInOsc = false

    const parsed = parseOsc633Payload(payload, this.expectedNonce)
    if (parsed.accepted) {
      events.push(parsed.event)
      segments.push({ kind: 'event', event: parsed.event })
    } else {
      rejectedEvents.push(parsed.rejected)
    }
  }
}

export class Osc633CommandTracker {
  private readonly parser: Osc633StreamParser
  private readonly vtStripper = new VtStreamStripper()
  private readonly maxEntries: number
  private readonly maxTotalBytes: number
  private readonly now: () => number

  private phase: TerminalPhase = 'idle'
  private cwd = ''
  private lastExitCode: number | null = null
  private entries: TerminalCommandEntry[] = []
  private headIndex = 0
  private activeEntry: TerminalCommandEntry | null = null
  private totalBytes = 0
  private nextId = 1
  private rejectedCount = 0
  private evictedCount = 0

  constructor(options: Osc633TrackerOptions = {}) {
    this.maxEntries = Math.max(1, Math.floor(options.maxEntries ?? MAX_COMMAND_HISTORY_ENTRIES))
    this.maxTotalBytes = Math.max(1, Math.floor(options.maxTotalBytes ?? MAX_COMMAND_HISTORY_BYTES))
    this.now = options.now ?? (() => Date.now())
    this.parser = new Osc633StreamParser({ expectedNonce: options.expectedNonce })
  }

  public setExpectedNonce(nonce: string | undefined): void {
    this.parser.setExpectedNonce(nonce)
  }

  public getExpectedNonce(): string | undefined {
    return this.parser.getExpectedNonce()
  }

  public clear(): void {
    this.parser.reset()
    this.vtStripper.reset()
    this.phase = 'idle'
    this.lastExitCode = null
    this.entries = []
    this.headIndex = 0
    this.activeEntry = null
    this.totalBytes = 0
    this.rejectedCount = 0
    this.evictedCount = 0
  }

  public feed(chunk: string): Osc633FeedResult {
    const result = this.parser.feed(chunk)
    this.rejectedCount += result.rejectedEvents.length

    for (const seg of result.segments) {
      if (seg.kind === 'event') {
        this.applyEvent(seg.event)
      } else {
        this.appendOutputText(seg.text)
      }
    }

    return result
  }

  /**
   * Direct bounded command insertion helper (also enforces maxEntries & maxTotalBytes FIFO caps).
   */
  public pushCommandEntry(input: {
    commandLine: string
    cwd?: string
    status?: CommandExecutionStatus
    exitCode?: number | null
    startedAt?: number
    finishedAt?: number | null
    output?: string
  }): TerminalCommandEntry {
    const cwd = input.cwd ?? this.cwd
    const rawCmd = input.commandLine
    const rawOutput = input.output ?? ''
    const baseCwdBytes = utf8ByteLength(cwd)

    let commandLine = rawCmd
    let truncated = false
    if (baseCwdBytes + utf8ByteLength(commandLine) > this.maxTotalBytes) {
      const cmdBudget = Math.max(0, this.maxTotalBytes - baseCwdBytes)
      commandLine = sliceHeadToMaxBytes(commandLine, cmdBudget)
      truncated = true
    }

    const baseBytes = baseCwdBytes + utf8ByteLength(commandLine)
    const remainingBudget = Math.max(0, this.maxTotalBytes - baseBytes)
    let output = rawOutput
    if (utf8ByteLength(output) > remainingBudget) {
      output = sliceTailToMaxBytes(output, remainingBudget)
      truncated = true
    }

    const byteLength = baseBytes + utf8ByteLength(output)
    const entry: TerminalCommandEntry = {
      id: this.nextId++,
      commandLine,
      cwd,
      status: input.status ?? 'completed',
      exitCode: input.exitCode ?? null,
      startedAt: input.startedAt ?? this.now(),
      finishedAt: input.finishedAt ?? (input.status === 'running' ? null : this.now()),
      output,
      byteLength,
      truncated,
    }

    this.enqueueEntry(entry)
    return entry
  }

  public getCommands(): readonly TerminalCommandEntry[] {
    return this.headIndex === 0 ? this.entries : this.entries.slice(this.headIndex)
  }

  public getSnapshot(): Osc633TrackerSnapshot {
    return {
      phase: this.phase,
      cwd: this.cwd,
      lastExitCode: this.lastExitCode,
      commands: this.getCommands(),
      activeCommand: this.activeEntry,
      totalBytes: this.totalBytes,
      maxEntries: this.maxEntries,
      maxTotalBytes: this.maxTotalBytes,
      rejectedCount: this.rejectedCount,
      evictedCount: this.evictedCount,
    }
  }

  private applyEvent(event: Osc633Event): void {
    switch (event.type) {
      case 'A':
        this.phase = 'prompt'
        break

      case 'B':
        this.phase = 'input'
        break

      case 'C': {
        this.vtStripper.reset()
        this.phase = 'running'
        if (!this.activeEntry || this.activeEntry.status === 'completed') {
          const entry = this.pushCommandEntry({
            commandLine: '',
            cwd: this.cwd,
            status: 'running',
            exitCode: null,
            startedAt: this.now(),
            finishedAt: null,
            output: '',
          })
          this.activeEntry = entry
        } else {
          this.activeEntry.status = 'running'
          this.activeEntry.startedAt = this.now()
        }
        break
      }

      case 'D': {
        this.lastExitCode = event.exitCode
        if (this.activeEntry) {
          this.activeEntry.status = 'completed'
          this.activeEntry.exitCode = event.exitCode
          this.activeEntry.finishedAt = this.now()
          this.activeEntry = null
        }
        this.phase = 'idle'
        break
      }

      case 'E': {
        if (this.activeEntry && this.activeEntry.status === 'pending' && !this.activeEntry.commandLine) {
          this.replaceEntryCommandLine(this.activeEntry, event.commandLine)
        } else {
          const entry = this.pushCommandEntry({
            commandLine: event.commandLine,
            cwd: this.cwd,
            status: 'pending',
            exitCode: null,
            startedAt: this.now(),
            finishedAt: null,
            output: '',
          })
          this.activeEntry = entry
        }
        break
      }

      case 'P': {
        if (event.key.toLowerCase() === 'cwd') {
          this.cwd = event.value
          if (this.activeEntry && this.activeEntry.status === 'pending' && !this.activeEntry.cwd) {
            this.replaceEntryCwd(this.activeEntry, event.value)
          }
        }
        break
      }
    }
  }

  private activeCount(): number {
    return this.entries.length - this.headIndex
  }

  private enqueueEntry(entry: TerminalCommandEntry): void {
    this.entries.push(entry)
    this.totalBytes += entry.byteLength
    this.evictToBounds()
  }

  private evictToBounds(): void {
    while (
      this.activeCount() > 0 &&
      (this.activeCount() > this.maxEntries || this.totalBytes > this.maxTotalBytes)
    ) {
      const oldest = this.entries[this.headIndex]
      this.headIndex += 1
      this.totalBytes = Math.max(0, this.totalBytes - oldest.byteLength)
      this.evictedCount += 1
      if (this.activeEntry && this.activeEntry.id === oldest.id) {
        this.activeEntry = null
      }
    }

    // Periodically compact dead prefix to keep backing array small
    if (this.headIndex > 256 && this.headIndex * 2 >= this.entries.length) {
      this.entries = this.entries.slice(this.headIndex)
      this.headIndex = 0
    }
  }

  private replaceEntryCommandLine(entry: TerminalCommandEntry, nextCommandLine: string): void {
    const fixedBytes = utf8ByteLength(entry.cwd) + utf8ByteLength(entry.output)
    const budget = Math.max(0, this.maxTotalBytes - fixedBytes)
    let cmd = nextCommandLine
    if (utf8ByteLength(cmd) > budget) {
      cmd = sliceHeadToMaxBytes(cmd, budget)
      entry.truncated = true
    }
    const oldBytes = entry.byteLength
    entry.commandLine = cmd
    entry.byteLength = fixedBytes + utf8ByteLength(cmd)
    this.totalBytes = Math.max(0, this.totalBytes - oldBytes + entry.byteLength)
    this.evictToBounds()
  }

  private replaceEntryCwd(entry: TerminalCommandEntry, nextCwd: string): void {
    const fixedBytes = utf8ByteLength(entry.commandLine) + utf8ByteLength(entry.output)
    const budget = Math.max(0, this.maxTotalBytes - fixedBytes)
    let cwd = nextCwd
    if (utf8ByteLength(cwd) > budget) {
      cwd = sliceHeadToMaxBytes(cwd, budget)
      entry.truncated = true
    }
    const oldBytes = entry.byteLength
    entry.cwd = cwd
    entry.byteLength = fixedBytes + utf8ByteLength(cwd)
    this.totalBytes = Math.max(0, this.totalBytes - oldBytes + entry.byteLength)
    this.evictToBounds()
  }

  private appendOutputText(rawVisibleText: string): void {
    if (!this.activeEntry || this.activeEntry.status !== 'running') {
      return
    }
    const cleanText = this.vtStripper.feed(rawVisibleText)
    if (!cleanText) return

    const entry = this.activeEntry
    const addedBytes = utf8ByteLength(cleanText)
    if (addedBytes === 0) return

    // Evict older entries first while keeping activeEntry intact
    while (this.activeCount() > 1 && this.totalBytes + addedBytes > this.maxTotalBytes) {
      const oldest = this.entries[this.headIndex]
      if (oldest.id === entry.id) break
      this.headIndex += 1
      this.totalBytes = Math.max(0, this.totalBytes - oldest.byteLength)
      this.evictedCount += 1
    }

    const headerBytes = utf8ByteLength(entry.commandLine) + utf8ByteLength(entry.cwd)
    const maxOutputBytes = Math.max(0, this.maxTotalBytes - headerBytes)
    const currentOutputBytes = entry.byteLength - headerBytes

    if (currentOutputBytes + addedBytes <= maxOutputBytes) {
      entry.output += cleanText
      entry.byteLength += addedBytes
      this.totalBytes += addedBytes
    } else {
      const combined = entry.output + cleanText
      const trimmed = sliceTailToMaxBytes(combined, maxOutputBytes)
      const nextBytes = headerBytes + utf8ByteLength(trimmed)
      this.totalBytes = Math.max(0, this.totalBytes - entry.byteLength + nextBytes)
      entry.output = trimmed
      entry.byteLength = nextBytes
      entry.truncated = true
    }

    if (this.headIndex > 256 && this.headIndex * 2 >= this.entries.length) {
      this.entries = this.entries.slice(this.headIndex)
      this.headIndex = 0
    }
  }
}
