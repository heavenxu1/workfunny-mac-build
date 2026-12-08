import type { FsEntry, WorkspaceInfo } from '../bridge/types'

type RawFsEntryLike = Partial<FsEntry> & {
  fullPath?: string
  modifiedAt?: string
}

function joinWorkspacePath(workspacePath: string | undefined, relativePath: string): string {
  const rel = relativePath.replace(/^[/\\]+/, '')
  if (!workspacePath) return rel
  const sep = workspacePath.includes('\\') ? '\\' : '/'
  const normalizedBase = workspacePath.replace(/[/\\]+$/, '')
  const normalizedRel = rel.replace(/[/\\]+/g, sep)
  return normalizedRel ? `${normalizedBase}${sep}${normalizedRel}` : normalizedBase
}

export function resolveFsEntryPath(entry: RawFsEntryLike | null | undefined): string {
  if (!entry) return ''
  const candidate = entry.path || entry.fullPath || entry.relativePath || entry.name || ''
  return candidate.trim()
}

export function normalizeFsEntry(
  raw: RawFsEntryLike,
  workspacePath?: string,
): FsEntry | null {
  const rawRel = (raw.relativePath || raw.name || '').trim()
  const resolvedPath =
    (raw.path || raw.fullPath || '').trim() ||
    (rawRel ? joinWorkspacePath(workspacePath, rawRel) : '')
  if (!resolvedPath) return null

  const normalizedRel = rawRel || resolvedPath.replace(/\\/g, '/')
  const name =
    (raw.name || '').trim() ||
    normalizedRel.split(/[\\/]/).filter(Boolean).pop() ||
    resolvedPath

  return {
    name,
    path: resolvedPath,
    fullPath: raw.fullPath || resolvedPath,
    relativePath: normalizedRel,
    isDirectory: Boolean(raw.isDirectory),
    size: raw.size,
    extension: raw.extension,
  }
}

export function normalizeListDirEntries(
  res: { entries?: RawFsEntryLike[] } | RawFsEntryLike[] | null | undefined,
  workspacePath?: string,
): FsEntry[] {
  const rawList = Array.isArray(res) ? res : (res?.entries ?? [])
  const normalized: FsEntry[] = []
  for (const item of rawList) {
    const entry = normalizeFsEntry(item, workspacePath)
    if (entry) normalized.push(entry)
  }
  return normalized.sort((a, b) => {
    if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1
    return a.name.localeCompare(b.name)
  })
}

export function normalizeFindFilesResult(
  res:
    | { files?: Array<string | RawFsEntryLike> }
    | Array<string | RawFsEntryLike>
    | null
    | undefined,
  workspacePath?: string,
): FsEntry[] {
  const rawList = Array.isArray(res) ? res : (res?.files ?? [])
  const results: FsEntry[] = []
  for (const item of rawList) {
    if (typeof item === 'string') {
      const rel = item.trim().replace(/\\/g, '/')
      if (!rel) continue
      const entry = normalizeFsEntry(
        {
          name: rel.split('/').pop() || rel,
          relativePath: rel,
          isDirectory: false,
        },
        workspacePath,
      )
      if (entry) results.push(entry)
      continue
    }
    const entry = normalizeFsEntry(item, workspacePath)
    if (entry) results.push(entry)
  }
  return results
}

export function normalizeWorkspacesResult(
  res:
    | { workspaces?: WorkspaceInfo[]; activeWorkspaceId?: string }
    | WorkspaceInfo[]
    | null
    | undefined,
): { workspaces: WorkspaceInfo[]; activeWorkspaceId?: string } {
  if (Array.isArray(res)) {
    return { workspaces: res }
  }
  return {
    workspaces: res?.workspaces ?? [],
    activeWorkspaceId: res?.activeWorkspaceId,
  }
}
