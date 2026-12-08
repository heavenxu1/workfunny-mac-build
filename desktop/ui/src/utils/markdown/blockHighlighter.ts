import { Lexer, Marked, Renderer, type Links, type Tokens } from 'marked'
import hljs from 'highlight.js/lib/common'
import createDOMPurify, {
  type Config as DomPurifyConfig,
  type DOMPurify as DomPurifyInstance,
  type WindowLike,
} from 'dompurify'
import { escapeFrozenOrFinal } from './tailRemend.ts'

export type MarkedLinksMap = Links

export function escapeHtml(text: string): string {
  return text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;')
}

const SAFE_DATA_IMAGE_URI_RE = /^data:image\/(?:png|jpeg|webp|gif);base64,[A-Za-z0-9+/=]+$/i
const SAFE_HLJS_CLASS_RE = /^(?:hljs(?:-[a-z0-9_-]+)?(?:\s+hljs(?:-[a-z0-9_-]+)?)*)$/i

function decodeEntitiesForSchemeCheck(raw: string): string {
  return raw
    .replace(/&#x([0-9a-f]+);?/gi, (_, hex: string) => {
      const code = Number.parseInt(hex, 16)
      return Number.isFinite(code) && code >= 0 && code <= 0x10ffff ? String.fromCodePoint(code) : ''
    })
    .replace(/&#([0-9]+);?/g, (_, dec: string) => {
      const code = Number.parseInt(dec, 10)
      return Number.isFinite(code) && code >= 0 && code <= 0x10ffff ? String.fromCodePoint(code) : ''
    })
    .replace(/&(tab|newline|colon|amp);/gi, (full, name: string) => {
      switch (name.toLowerCase()) {
        case 'tab':
          return '\t'
        case 'newline':
          return '\n'
        case 'colon':
          return ':'
        case 'amp':
          return '&'
        default:
          return full
      }
    })
}

export function isSafeInlineImageDataUri(src: string | null | undefined): boolean {
  if (!src) return false
  const trimmed = src.trim()
  if (!trimmed) return false
  return SAFE_DATA_IMAGE_URI_RE.test(trimmed)
}

export function isSafeHref(href: string | null | undefined): boolean {
  if (!href) return false
  const trimmed = href.trim()
  if (!trimmed) return false

  const normalized = decodeEntitiesForSchemeCheck(trimmed).replace(/[\u0000-\u0020\u007f-\u009f]+/g, '')
  if (!normalized) return false
  if (normalized.startsWith('//')) return false
  if (normalized.startsWith('#')) return true
  if (normalized.startsWith('/')) return true

  // Block any explicit non-whitelisted scheme (e.g. javascript:, vbscript:, data:, file:)
  if (/^[a-z][a-z0-9+.-]*:/i.test(normalized)) {
    if (!/^(?:https?|mailto):/i.test(normalized)) {
      return false
    }
    try {
      const parsed = new URL(normalized)
      return parsed.protocol === 'http:' || parsed.protocol === 'https:' || parsed.protocol === 'mailto:'
    } catch {
      return false
    }
  }

  // Relative path without scheme (must not start with protocol-relative //)
  try {
    const parsed = new URL(normalized, 'https://workfunny.local')
    return parsed.protocol === 'https:'
  } catch {
    return false
  }
}

const MARKDOWN_ALLOWED_TAGS = [
  'h1',
  'h2',
  'h3',
  'h4',
  'h5',
  'h6',
  'p',
  'br',
  'hr',
  'blockquote',
  'div',
  'span',
  'pre',
  'code',
  'kbd',
  'mark',
  'sub',
  'sup',
  'strong',
  'b',
  'em',
  'i',
  'del',
  's',
  'ul',
  'ol',
  'li',
  'input',
  'table',
  'thead',
  'tbody',
  'tfoot',
  'tr',
  'th',
  'td',
  'a',
  'img',
  'button',
]

const MARKDOWN_ALLOWED_ATTR = [
  'href',
  'title',
  'target',
  'rel',
  'src',
  'alt',
  'loading',
  'width',
  'height',
  'class',
  'type',
  'checked',
  'disabled',
  'align',
  'start',
  'data-copy-code',
  'tabindex',
  'role',
  'aria-label',
]

const MARKDOWN_FORBID_TAGS = [
  'script',
  'style',
  'svg',
  'animate',
  'animatemotion',
  'animatetransform',
  'set',
  'iframe',
  'object',
  'embed',
  'form',
  'base',
  'meta',
  'link',
  'noscript',
  'template',
  'slot',
  'math',
  'textarea',
  'select',
  'option',
  'video',
  'audio',
  'source',
]

const MARKDOWN_FORBID_ATTR = ['style', 'srcdoc', 'formaction', 'xlink:href', 'xmlns']

const MARKDOWN_SANITIZE_CONFIG: DomPurifyConfig = {
  ALLOWED_TAGS: MARKDOWN_ALLOWED_TAGS,
  ALLOWED_ATTR: MARKDOWN_ALLOWED_ATTR,
  FORBID_TAGS: MARKDOWN_FORBID_TAGS,
  FORBID_ATTR: MARKDOWN_FORBID_ATTR,
  ALLOWED_NAMESPACES: ['http://www.w3.org/1999/xhtml'],
  ALLOWED_URI_REGEXP: /^(?:(?:https?|mailto):|[^a-z]|[a-z+.\-]+(?:[^a-z+.\-:]|$))/i,
  ALLOW_DATA_ATTR: false,
  ALLOW_ARIA_ATTR: false,
  ALLOW_UNKNOWN_PROTOCOLS: false,
}

const CODE_SANITIZE_CONFIG: DomPurifyConfig = {
  ALLOWED_TAGS: ['span'],
  ALLOWED_ATTR: ['class'],
  FORBID_TAGS: MARKDOWN_FORBID_TAGS,
  FORBID_ATTR: MARKDOWN_FORBID_ATTR,
  ALLOWED_NAMESPACES: ['http://www.w3.org/1999/xhtml'],
  ALLOW_DATA_ATTR: false,
  ALLOW_ARIA_ATTR: false,
  ALLOW_UNKNOWN_PROTOCOLS: false,
}

let cachedPurifiers: { markdown: DomPurifyInstance; code: DomPurifyInstance } | null = null

function resolveDomWindow(): WindowLike | null {
  if (typeof window !== 'undefined' && typeof window.document !== 'undefined') {
    return window as unknown as WindowLike
  }
  const globalWindow = (globalThis as { window?: WindowLike }).window
  if (globalWindow && typeof globalWindow.document !== 'undefined') {
    return globalWindow
  }

  // Node.js test fallback via process.getBuiltinModule so Vite browser builds never reference or bundle jsdom.
  const nodeProcess = (
    globalThis as {
      process?: {
        versions?: { node?: string }
        getBuiltinModule?: (id: string) => unknown
      }
    }
  ).process

  if (nodeProcess?.versions?.node && typeof nodeProcess.getBuiltinModule === 'function') {
    try {
      const nodeModule = nodeProcess.getBuiltinModule('module') as
        | { createRequire?: (url: string) => (id: string) => unknown }
        | undefined
      const req = nodeModule?.createRequire?.(import.meta.url)
      const jsdomMod = req?.('jsdom') as
        | { JSDOM?: new (html: string) => { window: WindowLike } }
        | undefined
      if (jsdomMod?.JSDOM) {
        return new jsdomMod.JSDOM('').window
      }
    } catch {
      return null
    }
  }
  return null
}

function getPurifiers(): { markdown: DomPurifyInstance; code: DomPurifyInstance } | null {
  if (cachedPurifiers && cachedPurifiers.markdown.isSupported && cachedPurifiers.code.isSupported) {
    return cachedPurifiers
  }

  const domWindow = resolveDomWindow()
  if (!domWindow) return null

  const markdown = createDOMPurify(domWindow)
  const code = createDOMPurify(domWindow)
  if (!markdown.isSupported || !code.isSupported) return null

  markdown.addHook('afterSanitizeAttributes', (node) => {
    const tag = node.tagName
    if (tag === 'IMG') {
      const src = node.getAttribute('src')
      if (!isSafeInlineImageDataUri(src)) {
        node.parentNode?.removeChild(node)
        return
      }
      node.setAttribute('src', src!.trim())
      node.setAttribute('loading', 'lazy')
      return
    }

    if (tag === 'A') {
      const href = node.getAttribute('href')
      if (!isSafeHref(href)) {
        node.removeAttribute('href')
        node.removeAttribute('target')
        node.removeAttribute('rel')
        return
      }
      node.setAttribute('href', href!.trim())
      node.setAttribute('target', '_blank')
      node.setAttribute('rel', 'noopener noreferrer')
      return
    }

    if (tag === 'INPUT') {
      const inputType = node.getAttribute('type')?.toLowerCase()
      if (inputType !== 'checkbox' || !node.hasAttribute('disabled')) {
        node.parentNode?.removeChild(node)
      }
      return
    }

    if (tag === 'DIV' && node.getAttribute('class') === 'md-table-wrap') {
      node.setAttribute('tabindex', '0')
      node.setAttribute('role', 'region')
      node.setAttribute('aria-label', '数据表格')
      return
    }

    node.removeAttribute('tabindex')
    node.removeAttribute('role')
    node.removeAttribute('aria-label')

    if (tag === 'TD') {
      const cellText = (node.textContent || '').trim()
      if (cellText.length > 0 && cellText.length <= 8 && !/\s/.test(cellText)) {
        node.setAttribute('class', 'md-cell-compact')
      }
    }
  })

  code.addHook('afterSanitizeAttributes', (node) => {
    if (node.tagName === 'SPAN') {
      const cls = node.getAttribute('class')
      if (cls && !SAFE_HLJS_CLASS_RE.test(cls.trim())) {
        node.removeAttribute('class')
      }
    }
  })

  cachedPurifiers = { markdown, code }
  return cachedPurifiers
}

export function sanitizeMarkdownHtml(html: string): string {
  if (!html) return ''
  const purifiers = getPurifiers()
  if (!purifiers) {
    // Fail closed if DOM environment is unavailable.
    return escapeHtml(html)
  }
  return purifiers.markdown.sanitize(html, MARKDOWN_SANITIZE_CONFIG)
}

export function sanitizeCodeHtml(html: string): string {
  if (!html) return ''
  const purifiers = getPurifiers()
  if (!purifiers) {
    return escapeHtml(html)
  }
  return purifiers.code.sanitize(html, CODE_SANITIZE_CONFIG)
}

const CALLOUT_LABELS: Record<string, { kind: string; label: string }> = {
  NOTE: { kind: 'note', label: '说明' },
  TIP: { kind: 'tip', label: '建议' },
  IMPORTANT: { kind: 'important', label: '重要' },
  WARNING: { kind: 'warning', label: '注意' },
  CAUTION: { kind: 'caution', label: '警告' },
}

const baseRenderer = new Renderer()

const marked = new Marked({
  gfm: true,
  breaks: true,
})

marked.use({
  renderer: {
    code({ text, lang }: Tokens.Code) {
      const language = (lang || '').trim().toLowerCase()
      let highlighted: string
      try {
        if (language && hljs.getLanguage(language)) {
          highlighted = hljs.highlight(text, { language }).value
        } else {
          highlighted = hljs.highlightAuto(text).value
        }
      } catch {
        highlighted = escapeHtml(text)
      }
      const displayLang = escapeHtml(language || 'text')
      const safeLangClass = (language || 'text').replace(/[^a-z0-9_-]/gi, '') || 'text'
      const encodedRaw = encodeURIComponent(text)

      return `<div class="code-block-wrapper">
  <div class="code-block-header">
    <span class="code-lang-badge">${displayLang}</span>
    <button type="button" class="code-copy-btn" data-copy-code="${encodedRaw}">复制代码</button>
  </div>
  <pre><code class="hljs language-${safeLangClass}">${highlighted}</code></pre>
</div>`
    },

    html({ text }: Tokens.HTML | Tokens.Tag) {
      if (/^<br\s*\/?>$/i.test(text.trim())) {
        return '<br>'
      }
      return escapeHtml(text)
    },

    link(this: Renderer, { href, title, tokens }: Tokens.Link) {
      const label = this.parser.parseInline(tokens)
      if (!isSafeHref(href)) {
        return label
      }
      const safeHref = escapeHtml(href!.trim())
      const titleAttr = title ? ` title="${escapeHtml(title)}"` : ''
      return `<a href="${safeHref}"${titleAttr} target="_blank" rel="noopener noreferrer">${label}</a>`
    },

    image({ href, text }: Tokens.Image) {
      const alt = escapeHtml(text || 'image')
      if (isSafeInlineImageDataUri(href)) {
        return `<img src="${escapeHtml(href!.trim())}" alt="${alt}" loading="lazy" />`
      }
      if (isSafeHref(href)) {
        return `<a href="${escapeHtml(href!.trim())}" target="_blank" rel="noopener noreferrer">[图片: ${alt}]</a>`
      }
      return `[图片: ${alt}]`
    },

    blockquote(this: Renderer, { tokens }: Tokens.Blockquote) {
      const body = this.parser.parse(tokens)
      const calloutMatch = body.match(/^\s*<p>\s*\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*(?:<br\s*\/?>|\n)?/i)
      if (calloutMatch) {
        const meta = CALLOUT_LABELS[calloutMatch[1].toUpperCase()]
        if (meta) {
          const cleaned = body.replace(calloutMatch[0], '<p>').replace(/<p>\s*<\/p>/, '')
          return `<blockquote class="md-callout md-callout-${meta.kind}"><div class="md-callout-title">${meta.label}</div>${cleaned}</blockquote>\n`
        }
      }
      return `<blockquote>\n${body}</blockquote>\n`
    },

    table(this: Renderer, token: Tokens.Table) {
      baseRenderer.parser = this.parser
      const html = baseRenderer.table(token)
      return `<div class="md-table-wrap" tabindex="0" role="region" aria-label="数据表格">${html}</div>\n`
    },
  },
})

export function extractDocumentLinks(fullText: string): MarkedLinksMap {
  if (!fullText) return {}
  const tokens = marked.lexer(escapeFrozenOrFinal(fullText))
  return tokens.links ?? {}
}

/**
 * Renders a single pre-escaped/pre-repaired Markdown block to sanitized HTML,
 * optionally resolving cross-block reference links from a full-document lexer pass.
 */
export function renderMarkdownBlock(blockSource: string, links?: MarkedLinksMap): string {
  if (!blockSource) return ''
  if (links && Object.keys(links).length > 0) {
    const lexer = new Lexer({ gfm: true, breaks: true })
    Object.assign(lexer.tokens.links, links)
    const tokens = lexer.lex(blockSource)
    const rendered = marked.parser(tokens)
    return sanitizeMarkdownHtml(rendered)
  }
  const rendered = marked.parse(blockSource, { async: false }) as string
  return sanitizeMarkdownHtml(rendered)
}

/**
 * Full-document static Markdown rendering with safe frozen/final escaping and DOMPurify sanitization.
 */
export function renderMarkdownDocument(source: string): string {
  if (!source) return ''
  const escaped = escapeFrozenOrFinal(source)
  const rendered = marked.parse(escaped, { async: false }) as string
  return sanitizeMarkdownHtml(rendered)
}

export function highlightCodeLines(source: string, language?: string): string[] {
  const safeSource = source ?? ''
  const lang = (language || '').trim().toLowerCase()
  let html: string
  if (lang && lang !== 'plaintext' && hljs.getLanguage(lang)) {
    try {
      html = hljs.highlight(safeSource, { language: lang }).value
    } catch {
      html = escapeHtml(safeSource)
    }
  } else {
    html = escapeHtml(safeSource)
  }
  return sanitizeCodeHtml(html).split('\n')
}
