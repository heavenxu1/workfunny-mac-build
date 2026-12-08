import test from 'node:test'
import assert from 'node:assert/strict'
import {
  normalizeFindFilesResult,
  normalizeListDirEntries,
  normalizeWorkspacesResult,
  resolveFsEntryPath,
} from '../src/utils/fsEntries.ts'

test('normalizeListDirEntries maps backend fullPath DTOs to distinct path keys and keeps directories expandable', () => {
  const backendResponse = {
    workspacePath: 'D:\\Work\\Funny',
    currentPath: 'D:\\Work\\Funny',
    entries: [
      { name: 'README.md', relativePath: 'README.md', fullPath: 'D:\\Work\\Funny\\README.md', isDirectory: false, size: 120 },
      { name: 'scripts', relativePath: 'scripts', fullPath: 'D:\\Work\\Funny\\scripts', isDirectory: true },
      { name: '.agents', relativePath: '.agents', fullPath: 'D:\\Work\\Funny\\.agents', isDirectory: true },
    ],
  }

  const entries = normalizeListDirEntries(backendResponse, 'D:\\Work\\Funny')
  assert.deepEqual(entries.map((e) => e.name), ['.agents', 'scripts', 'README.md'])
  assert.equal(entries[0].path, 'D:\\Work\\Funny\\.agents')
  assert.equal(entries[1].path, 'D:\\Work\\Funny\\scripts')
  assert.notEqual(resolveFsEntryPath(entries[0]), resolveFsEntryPath(entries[1]))

  // Expanding one directory must only match that exact directory, never siblings
  const expandedDirs = new Set([resolveFsEntryPath(entries[0])])
  assert.equal(expandedDirs.has(resolveFsEntryPath(entries[0])), true)
  assert.equal(expandedDirs.has(resolveFsEntryPath(entries[1])), false)
})

test('normalizeFindFilesResult supports both backend string arrays and mock FsEntry arrays', () => {
  const fromBackend = normalizeFindFilesResult(
    { files: ['src/App.vue', 'README.md'], totalMatched: 2, truncated: false },
    'D:\\Work\\Funny',
  )
  assert.equal(fromBackend.length, 2)
  assert.equal(fromBackend[0].name, 'App.vue')
  assert.equal(fromBackend[0].relativePath, 'src/App.vue')
  assert.equal(fromBackend[0].path, 'D:\\Work\\Funny\\src\\App.vue')

  const fromMock = normalizeFindFilesResult({
    files: [{ name: 'App.vue', path: '/ws/App.vue', relativePath: 'App.vue', isDirectory: false }],
  })
  assert.equal(fromMock[0].path, '/ws/App.vue')
})

test('normalizeWorkspacesResult handles both backend array and wrapped object responses', () => {
  const fromBackend = normalizeWorkspacesResult([
    { id: 'ws-1', name: 'Funny', path: 'D:\\Work\\Funny' },
  ])
  assert.equal(fromBackend.workspaces.length, 1)
  assert.equal(fromBackend.workspaces[0].id, 'ws-1')

  const fromWrapped = normalizeWorkspacesResult({
    workspaces: [{ id: 'ws-2', name: 'Docs', path: 'D:\\Work\\Docs' }],
    activeWorkspaceId: 'ws-2',
  })
  assert.equal(fromWrapped.workspaces.length, 1)
  assert.equal(fromWrapped.activeWorkspaceId, 'ws-2')
})
