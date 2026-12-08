import type { ChatSession, WorkspaceInfo } from '@/bridge/types'

export interface SessionGroup {
  key: string
  label: string
  path: string
  workspaceId: string | null
  isTemporary: boolean
  isActiveWorkspace: boolean
  latestUpdatedAt: number
  sessions: ChatSession[]
}

function parseTimestamp(iso?: string): number {
  if (!iso) return 0
  const ms = Date.parse(iso)
  return Number.isFinite(ms) ? ms : 0
}

export function groupSessionsByWorkspace(
  sessions: readonly ChatSession[],
  workspaces: readonly WorkspaceInfo[],
  activeWorkspaceId?: string | null,
): SessionGroup[] {
  const workspaceById = new Map<string, WorkspaceInfo>()
  for (const ws of workspaces) {
    if (ws?.id) {
      workspaceById.set(ws.id, ws)
    }
  }

  const groupMap = new Map<string, SessionGroup>()

  if (activeWorkspaceId && workspaceById.has(activeWorkspaceId)) {
    const activeWs = workspaceById.get(activeWorkspaceId)!
    groupMap.set(`ws:${activeWs.id}`, {
      key: `ws:${activeWs.id}`,
      label: activeWs.name,
      path: activeWs.path,
      workspaceId: activeWs.id,
      isTemporary: false,
      isActiveWorkspace: true,
      latestUpdatedAt: 0,
      sessions: [],
    })
  }

  for (const session of sessions) {
    const isExplicitTemp = session.sessionKind === 'temporary'
    const ws = !isExplicitTemp && session.workspaceId ? workspaceById.get(session.workspaceId) : undefined
    const key = ws ? `ws:${ws.id}` : 'temp'

    let group = groupMap.get(key)
    if (!group) {
      group = ws
        ? {
            key,
            label: ws.name,
            path: ws.path,
            workspaceId: ws.id,
            isTemporary: false,
            isActiveWorkspace: ws.id === activeWorkspaceId,
            latestUpdatedAt: 0,
            sessions: [],
          }
        : {
            key: 'temp',
            label: '临时目录',
            path: '',
            workspaceId: null,
            isTemporary: true,
            isActiveWorkspace: false,
            latestUpdatedAt: 0,
            sessions: [],
          }
      groupMap.set(key, group)
    }

    group.sessions.push(session)
    const ts = parseTimestamp(session.updatedAt)
    if (ts > group.latestUpdatedAt) {
      group.latestUpdatedAt = ts
    }
  }

  const groups = Array.from(groupMap.values())
  for (const g of groups) {
    g.sessions.sort((a, b) => parseTimestamp(b.updatedAt) - parseTimestamp(a.updatedAt))
  }

  groups.sort((a, b) => {
    if (a.isActiveWorkspace !== b.isActiveWorkspace) {
      return a.isActiveWorkspace ? -1 : 1
    }
    if (a.isTemporary !== b.isTemporary) {
      return a.isTemporary ? 1 : -1
    }
    return b.latestUpdatedAt - a.latestUpdatedAt
  })

  return groups
}
