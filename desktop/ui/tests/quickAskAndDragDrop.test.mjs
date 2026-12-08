import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const uiRoot = path.resolve(__dirname, '..')

test('quick-ask.html and vite multi-page config exist without vue-router or main heartbeat', () => {
  const quickAskHtmlPath = path.join(uiRoot, 'quick-ask.html')
  assert.equal(fs.existsSync(quickAskHtmlPath), true, 'quick-ask.html must exist')
  const quickAskHtml = fs.readFileSync(quickAskHtmlPath, 'utf8')
  assert.match(quickAskHtml, /data-window-kind="quick-ask"/)
  assert.match(quickAskHtml, /\/src\/quick-ask\/main\.ts/)

  const viteConfig = fs.readFileSync(path.join(uiRoot, 'vite.config.ts'), 'utf8')
  assert.match(viteConfig, /quick-ask\.html/)

  const pkg = JSON.parse(fs.readFileSync(path.join(uiRoot, 'package.json'), 'utf8'))
  assert.equal(pkg.dependencies?.['vue-router'], undefined, 'quick-ask entry must not use vue-router')

  const quickAskMain = fs.readFileSync(path.join(uiRoot, 'src', 'quick-ask', 'main.ts'), 'utf8')
  const quickAskApp = fs.readFileSync(path.join(uiRoot, 'src', 'quick-ask', 'QuickAskApp.vue'), 'utf8')
  assert.doesNotMatch(quickAskMain, /vue-router/)
  assert.doesNotMatch(quickAskApp, /vue-router/)
  assert.doesNotMatch(quickAskApp, /app\.heartbeat/)
})

test('document-level dragover/drop call preventDefault and rpc.ts uses postMessageWithAdditionalObjects', () => {
  const chatWorkspace = fs.readFileSync(path.join(uiRoot, 'src', 'components', 'ChatWorkspace.vue'), 'utf8')
  assert.match(chatWorkspace, /document\.addEventListener\('dragover',\s*handleDocumentDragOver\)/)
  assert.match(chatWorkspace, /document\.addEventListener\('drop',\s*handleDocumentDrop\)/)
  assert.match(chatWorkspace, /function handleDocumentDragOver[\s\S]*?e\.preventDefault\(\)/)
  assert.match(chatWorkspace, /function handleDocumentDrop[\s\S]*?e\.preventDefault\(\)/)
  assert.match(chatWorkspace, /issueDragDropGrants/)

  const quickAskApp = fs.readFileSync(path.join(uiRoot, 'src', 'quick-ask', 'QuickAskApp.vue'), 'utf8')
  assert.match(quickAskApp, /document\.addEventListener\('dragover',\s*handleDocumentDragOver\)/)
  assert.match(quickAskApp, /document\.addEventListener\('drop',\s*handleDocumentDrop\)/)
  assert.match(quickAskApp, /e\.preventDefault\(\)/)
  assert.match(quickAskApp, /issueDragDropGrants/)

  const rpcTs = fs.readFileSync(path.join(uiRoot, 'src', 'bridge', 'rpc.ts'), 'utf8')
  assert.match(rpcTs, /postMessageWithAdditionalObjects/)
  assert.match(rpcTs, /type:\s*'req'/)
  assert.match(rpcTs, /host\.issueDragDropGrants/)
})
