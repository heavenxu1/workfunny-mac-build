import test from 'node:test'
import assert from 'node:assert/strict'
import { groupSessionsByWorkspace } from '../src/utils/sessionGroups.ts'
import { renderMarkdown } from '../src/utils/markdown.ts'

test('groupSessionsByWorkspace groups by project directory and places unassigned/temporary under 临时目录', () => {
  const workspaces = [
    { id: 'ws-1', name: 'Funny', path: 'D:/Work/Funny', lastOpenedAt: '2026-12-03T10:00:00Z' },
    { id: 'ws-2', name: 'Admin', path: 'D:/Work/Admin', lastOpenedAt: '2026-12-02T10:00:00Z' },
  ]
  const sessions = [
    { id: 's1', title: 'Old Funny', workspaceId: 'ws-1', updatedAt: '2026-12-03T08:00:00Z' },
    { id: 's2', title: 'Temp No Ws', workspaceId: null, updatedAt: '2026-12-03T11:00:00Z' },
    { id: 's3', title: 'Admin Task', workspaceId: 'ws-2', updatedAt: '2026-12-03T09:00:00Z' },
    { id: 's4', title: 'New Funny', workspaceId: 'ws-1', updatedAt: '2026-12-03T12:00:00Z' },
    { id: 's5', title: 'Explicit Temp', workspaceId: 'ws-1', sessionKind: 'temporary', updatedAt: '2026-12-03T12:30:00Z' },
    { id: 's6', title: 'Orphan Ws', workspaceId: 'ws-deleted', updatedAt: '2026-12-03T07:00:00Z' },
  ]

  const groups = groupSessionsByWorkspace(sessions, workspaces, 'ws-2')
  assert.equal(groups.length, 3)

  // Active workspace first
  assert.equal(groups[0].label, 'Admin')
  assert.equal(groups[0].isActiveWorkspace, true)
  assert.deepEqual(groups[0].sessions.map((s) => s.id), ['s3'])

  // Other project workspace sorted with newest session first
  assert.equal(groups[1].label, 'Funny')
  assert.equal(groups[1].isTemporary, false)
  assert.deepEqual(groups[1].sessions.map((s) => s.id), ['s4', 's1'])

  // Temporary / unassigned / deleted-workspace sessions at the bottom under 临时目录
  assert.equal(groups[2].label, '临时目录')
  assert.equal(groups[2].isTemporary, true)
  assert.deepEqual(groups[2].sessions.map((s) => s.id), ['s5', 's2', 's6'])
})

test('groupSessionsByWorkspace still displays active workspace header when it has zero sessions', () => {
  const workspaces = [{ id: 'ws-1', name: 'Funny', path: 'D:/Work/Funny', lastOpenedAt: '2026-12-03T10:00:00Z' }]
  const groups = groupSessionsByWorkspace([], workspaces, 'ws-1')
  assert.equal(groups.length, 1)
  assert.equal(groups[0].label, 'Funny')
  assert.equal(groups[0].sessions.length, 0)
})

test('renderMarkdown formats callouts, tables, code blocks, and escapes unsafe raw HTML', () => {
  const md = [
    '## 四、工程质量与流程门禁',
    '',
    '请更新 `docs/progress.md` 并避开 <script>alert(1)</script> 和 <el-input> 标签。',
    '',
    '> [!WARNING]',
    '> 注意检查 `verify-stamp.mjs`',
    '',
    '| 列A | 列B |',
    '| --- | --- |',
    '| 1 | 2 |',
    '',
    '[安全链接](https://example.com) [危险链接](javascript:alert(1))',
    '',
    '```ts',
    'const x: number = 42',
    '```',
  ].join('\n')

  const html = renderMarkdown(md)
  assert.match(html, /<h2>四、工程质量与流程门禁<\/h2>/)
  assert.match(html, /<code>docs\/progress\.md<\/code>/)
  assert.ok(!html.includes('<script>'), 'raw <script> must be escaped')
  assert.ok(html.includes('&lt;script&gt;alert(1)&lt;/script&gt;'))
  assert.ok(html.includes('&lt;el-input&gt;'))
  assert.match(html, /class="md-callout md-callout-warning"/)
  assert.match(html, /class="md-table-wrap"/)
  assert.match(html, /href="https:\/\/example\.com"/)
  assert.ok(!html.includes('javascript:alert'))
  assert.match(html, /class="code-lang-badge">ts<\/span>/)
  assert.match(html, /class="hljs language-ts"/)
})
