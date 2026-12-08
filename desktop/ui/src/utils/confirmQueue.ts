import type { ToolConfirmRequestPayload } from '../bridge/types.ts'

export function enqueueToolConfirm(
  queue: readonly ToolConfirmRequestPayload[],
  payload: ToolConfirmRequestPayload | null | undefined,
): ToolConfirmRequestPayload[] {
  if (!payload?.requestId) return [...queue]
  if (queue.some((item) => item.requestId === payload.requestId)) {
    return [...queue]
  }
  return [...queue, payload]
}

export function dequeueToolConfirm(
  queue: readonly ToolConfirmRequestPayload[],
): { head: ToolConfirmRequestPayload | null; rest: ToolConfirmRequestPayload[] } {
  if (queue.length === 0) {
    return { head: null, rest: [] }
  }
  const [head, ...rest] = queue
  return { head, rest }
}

export function clearSessionToolConfirms(
  queue: readonly ToolConfirmRequestPayload[],
  sessionId: string | null | undefined,
): ToolConfirmRequestPayload[] {
  if (!sessionId) return [...queue]
  return queue.filter((item) => item.sessionId !== sessionId)
}

export function formatConfirmTarget(payload: ToolConfirmRequestPayload | null | undefined): string {
  if (!payload) return ''
  return payload.target || payload.command || payload.targetPath || ''
}

export function formatConfirmArguments(payload: ToolConfirmRequestPayload | null | undefined): string {
  if (!payload) return ''
  const raw = payload.argumentsJson ?? payload.arguments ?? ''
  if (!raw.trim()) return ''
  try {
    const parsed = JSON.parse(raw)
    return JSON.stringify(parsed, null, 2)
  } catch {
    return raw
  }
}
