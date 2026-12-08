export const MAX_A2UI_EXPR_DEPTH = 5

const FORBIDDEN_KEYS = new Set([
  '__proto__',
  'constructor',
  'prototype',
  '__defineGetter__',
  '__defineSetter__',
  '__lookupGetter__',
  '__lookupSetter__',
])

const FORBIDDEN_IDENTIFIERS = new Set([
  'eval',
  'Function',
  'Reflect',
  'Proxy',
  'globalThis',
  'window',
  'self',
  'global',
  'process',
  'require',
  'import',
  '__proto__',
  'constructor',
  'prototype',
])

export class A2uiEvalError extends Error {
  public readonly code: string

  public constructor(code: string, message: string) {
    super(message)
    this.name = 'A2uiEvalError'
    this.code = code
  }
}

type BuiltinFn = (...args: unknown[]) => unknown

const BUILTIN_FUNCTIONS: Record<string, BuiltinFn> = {
  // String helpers
  upper: (v) => String(v ?? '').toUpperCase(),
  lower: (v) => String(v ?? '').toLowerCase(),
  trim: (v) => String(v ?? '').trim(),
  concat: (...args) => args.map((a) => String(a ?? '')).join(''),
  join: (sep, ...items) => {
    const arr = items.length === 1 && Array.isArray(items[0]) ? items[0] : items
    return arr.map((a) => String(a ?? '')).join(String(sep ?? ''))
  },
  split: (v, sep) => String(v ?? '').split(String(sep ?? '')),
  replace: (v, search, rep) => String(v ?? '').split(String(search ?? '')).join(String(rep ?? '')),
  slice: (v, start, end) =>
    Array.isArray(v)
      ? v.slice(Number(start ?? 0), end === undefined ? undefined : Number(end))
      : String(v ?? '').slice(Number(start ?? 0), end === undefined ? undefined : Number(end)),
  len: (v) => (Array.isArray(v) || typeof v === 'string' ? v.length : 0),
  contains: (haystack, needle) =>
    Array.isArray(haystack) ? haystack.includes(needle) : String(haystack ?? '').includes(String(needle ?? '')),
  startsWith: (v, prefix) => String(v ?? '').startsWith(String(prefix ?? '')),
  endsWith: (v, suffix) => String(v ?? '').endsWith(String(suffix ?? '')),

  // Math & numeric formatting
  add: (...args) => args.reduce<number>((acc, cur) => acc + Number(cur ?? 0), 0),
  sub: (a, b) => Number(a ?? 0) - Number(b ?? 0),
  mul: (...args) => args.reduce<number>((acc, cur) => acc * Number(cur ?? 1), 1),
  div: (a, b) => {
    const denom = Number(b ?? 0)
    return denom === 0 ? 0 : Number(a ?? 0) / denom
  },
  mod: (a, b) => {
    const denom = Number(b ?? 0)
    return denom === 0 ? 0 : Number(a ?? 0) % denom
  },
  min: (...args) => (args.length === 0 ? 0 : Math.min(...args.map((a) => Number(a ?? 0)))),
  max: (...args) => (args.length === 0 ? 0 : Math.max(...args.map((a) => Number(a ?? 0)))),
  round: (v, digits = 0) => {
    const factor = Math.pow(10, Math.max(0, Math.min(6, Math.trunc(Number(digits ?? 0)))))
    return Math.round(Number(v ?? 0) * factor) / factor
  },
  floor: (v) => Math.floor(Number(v ?? 0)),
  ceil: (v) => Math.ceil(Number(v ?? 0)),
  abs: (v) => Math.abs(Number(v ?? 0)),
  formatNumber: (v, digits = 2) => {
    const n = Number(v ?? 0)
    if (!Number.isFinite(n)) return '0'
    return n.toFixed(Math.max(0, Math.min(6, Math.trunc(Number(digits ?? 2)))))
  },
  formatCurrency: (v, currency = '¥') => {
    const n = Number(v ?? 0)
    if (!Number.isFinite(n)) return `${String(currency)}0.00`
    return `${String(currency)}${n.toFixed(2)}`
  },
  percent: (v, digits = 1) => {
    const n = Number(v ?? 0) * 100
    if (!Number.isFinite(n)) return '0%'
    return `${n.toFixed(Math.max(0, Math.min(4, Math.trunc(Number(digits ?? 1)))))}%`
  },

  // Logic & comparison
  eq: (a, b) => a === b,
  ne: (a, b) => a !== b,
  gt: (a, b) => Number(a ?? 0) > Number(b ?? 0),
  gte: (a, b) => Number(a ?? 0) >= Number(b ?? 0),
  lt: (a, b) => Number(a ?? 0) < Number(b ?? 0),
  lte: (a, b) => Number(a ?? 0) <= Number(b ?? 0),
  and: (...args) => args.every(Boolean),
  or: (...args) => args.some(Boolean),
  not: (v) => !v,
  if: (cond, whenTrue, whenFalse) => (cond ? whenTrue : whenFalse),
  coalesce: (...args) => args.find((a) => a !== null && a !== undefined && a !== ''),
  default: (v, fallback) => (v === null || v === undefined || v === '' ? fallback : v),

  // Array helpers
  count: (v) => (Array.isArray(v) ? v.length : 0),
  first: (v) => (Array.isArray(v) && v.length > 0 ? v[0] : undefined),
  last: (v) => (Array.isArray(v) && v.length > 0 ? v[v.length - 1] : undefined),
  at: (v, idx) => (Array.isArray(v) ? v[Math.trunc(Number(idx ?? 0))] : undefined),
}

export const ALLOWED_A2UI_FUNCTIONS: ReadonlySet<string> = new Set(Object.keys(BUILTIN_FUNCTIONS))

export function resolveSafeDataPath(dataModel: Record<string, unknown>, rawPath: string): unknown {
  const normalized = rawPath.trim().replace(/^\/+/, '')
  if (!normalized) return undefined

  const segments = normalized.includes('/') ? normalized.split('/') : normalized.split('.')
  let current: unknown = dataModel

  for (const seg of segments) {
    if (!seg) continue
    if (FORBIDDEN_KEYS.has(seg)) {
      throw new A2uiEvalError('FORBIDDEN_PROPERTY_ACCESS', `Forbidden property access in path: '${seg}'`)
    }
    if (current === null || current === undefined || typeof current !== 'object') {
      return undefined
    }
    if (Array.isArray(current)) {
      if (seg === 'length') {
        current = current.length
        continue
      }
      const idx = Number(seg)
      if (!Number.isInteger(idx) || idx < 0 || idx >= current.length) {
        return undefined
      }
      current = current[idx]
      continue
    }
    const record = current as Record<string, unknown>
    if (!Object.prototype.hasOwnProperty.call(record, seg)) {
      return undefined
    }
    current = record[seg]
  }

  return current
}

type Token =
  | { type: 'ident'; value: string }
  | { type: 'string'; value: string }
  | { type: 'number'; value: number }
  | { type: 'lparen' }
  | { type: 'rparen' }
  | { type: 'comma' }
  | { type: 'dot' }

function tokenize(input: string): Token[] {
  const tokens: Token[] = []
  let i = 0

  while (i < input.length) {
    const ch = input[i]
    if (/\s/.test(ch)) {
      i++
      continue
    }
    if (ch === '(') {
      tokens.push({ type: 'lparen' })
      i++
      continue
    }
    if (ch === ')') {
      tokens.push({ type: 'rparen' })
      i++
      continue
    }
    if (ch === ',') {
      tokens.push({ type: 'comma' })
      i++
      continue
    }
    if (ch === '.') {
      tokens.push({ type: 'dot' })
      i++
      continue
    }
    if (ch === '"' || ch === "'") {
      const quote = ch
      i++
      let str = ''
      let closed = false
      while (i < input.length) {
        const c = input[i]
        if (c === '\\' && i + 1 < input.length) {
          const next = input[i + 1]
          if (next === 'n') str += '\n'
          else if (next === 't') str += '\t'
          else str += next
          i += 2
          continue
        }
        if (c === quote) {
          closed = true
          i++
          break
        }
        str += c
        i++
      }
      if (!closed) {
        throw new A2uiEvalError('EXPR_SYNTAX_ERROR', 'Unterminated string literal in A2UI expression')
      }
      tokens.push({ type: 'string', value: str })
      continue
    }
    if (/[0-9]/.test(ch) || (ch === '-' && i + 1 < input.length && /[0-9]/.test(input[i + 1]))) {
      let numStr = ch
      i++
      while (i < input.length && /[0-9.]/.test(input[i])) {
        numStr += input[i]
        i++
      }
      const parsed = Number(numStr)
      if (!Number.isFinite(parsed)) {
        throw new A2uiEvalError('EXPR_SYNTAX_ERROR', `Invalid number '${numStr}' in A2UI expression`)
      }
      tokens.push({ type: 'number', value: parsed })
      continue
    }
    if (/[a-zA-Z_$]/.test(ch)) {
      let ident = ch
      i++
      while (i < input.length && /[a-zA-Z0-9_$]/.test(input[i])) {
        ident += input[i]
        i++
      }
      tokens.push({ type: 'ident', value: ident })
      continue
    }
    throw new A2uiEvalError('EXPR_SYNTAX_ERROR', `Unexpected character '${ch}' in A2UI expression`)
  }

  return tokens
}

class ExpressionParser {
  private readonly tokens: Token[]
  private pos = 0
  private readonly dataModel: Record<string, unknown>

  public constructor(tokens: Token[], dataModel: Record<string, unknown>) {
    this.tokens = tokens
    this.dataModel = dataModel
  }

  public parse(): unknown {
    if (this.tokens.length === 0) return ''
    const result = this.parseExpression(0)
    if (this.pos < this.tokens.length) {
      throw new A2uiEvalError('EXPR_SYNTAX_ERROR', 'Unexpected trailing tokens in A2UI expression')
    }
    return result
  }

  private peek(): Token | undefined {
    return this.tokens[this.pos]
  }

  private consume(): Token | undefined {
    const tok = this.tokens[this.pos]
    this.pos++
    return tok
  }

  private parseExpression(depth: number): unknown {
    const tok = this.peek()
    if (!tok) {
      throw new A2uiEvalError('EXPR_SYNTAX_ERROR', 'Unexpected end of A2UI expression')
    }

    if (tok.type === 'string' || tok.type === 'number') {
      this.consume()
      return tok.value
    }

    if (tok.type === 'ident') {
      this.consume()
      const name = tok.value

      if (FORBIDDEN_IDENTIFIERS.has(name)) {
        throw new A2uiEvalError('FORBIDDEN_IDENTIFIER', `Forbidden identifier '${name}' in A2UI expression`)
      }

      const next = this.peek()
      if (next?.type === 'lparen') {
        const nextDepth = depth + 1
        if (nextDepth > MAX_A2UI_EXPR_DEPTH) {
          throw new A2uiEvalError(
            'EXPR_MAX_DEPTH_EXCEEDED',
            `A2UI expression nesting depth exceeds maximum of ${MAX_A2UI_EXPR_DEPTH}`,
          )
        }
        const fn = Object.prototype.hasOwnProperty.call(BUILTIN_FUNCTIONS, name)
          ? BUILTIN_FUNCTIONS[name]
          : undefined
        if (!fn) {
          throw new A2uiEvalError('UNKNOWN_FUNCTION', `Unknown or disallowed A2UI function '${name}'`)
        }
        this.consume() // '('
        const args: unknown[] = []
        if (this.peek()?.type !== 'rparen') {
          while (true) {
            args.push(this.parseExpression(nextDepth))
            if (this.peek()?.type === 'comma') {
              this.consume()
              continue
            }
            break
          }
        }
        if (this.peek()?.type !== 'rparen') {
          throw new A2uiEvalError('EXPR_SYNTAX_ERROR', `Expected ')' after arguments to '${name}'`)
        }
        this.consume() // ')'
        return fn(...args)
      }

      if (name === 'true') return true
      if (name === 'false') return false
      if (name === 'null') return null

      // Path identifier: ident(.ident)*
      const segments = [name]
      while (this.peek()?.type === 'dot') {
        this.consume()
        const segTok = this.consume()
        if (!segTok || segTok.type !== 'ident') {
          throw new A2uiEvalError('EXPR_SYNTAX_ERROR', 'Expected property name after "."')
        }
        if (FORBIDDEN_KEYS.has(segTok.value)) {
          throw new A2uiEvalError('FORBIDDEN_PROPERTY_ACCESS', `Forbidden property access '${segTok.value}'`)
        }
        segments.push(segTok.value)
      }
      return resolveSafeDataPath(this.dataModel, segments.join('.'))
    }

    throw new A2uiEvalError('EXPR_SYNTAX_ERROR', `Unexpected token '${tok.type}' in A2UI expression`)
  }
}

export function evaluateA2uiExpression(expr: string, dataModel: Record<string, unknown> = {}): unknown {
  const tokens = tokenize(expr)
  const parser = new ExpressionParser(tokens, dataModel)
  return parser.parse()
}

export function evaluateA2uiValue(
  value: unknown,
  dataModel: Record<string, unknown> = {},
  depth = 0,
): unknown {
  if (value === null || value === undefined) return value

  if (typeof value === 'string') {
    if (!value.includes('{{')) return value
    return value.replace(/\{\{([\s\S]*?)\}\}/g, (_match, inner: string) => {
      const evaluated = evaluateA2uiExpression(inner.trim(), dataModel)
      return evaluated === null || evaluated === undefined ? '' : String(evaluated)
    })
  }

  if (typeof value === 'number' || typeof value === 'boolean') {
    return value
  }

  if (typeof value === 'object' && !Array.isArray(value)) {
    const obj = value as Record<string, unknown>
    if (typeof obj.path === 'string' && Object.keys(obj).length === 1) {
      return resolveSafeDataPath(dataModel, obj.path)
    }

    const fnName = typeof obj.call === 'string' ? obj.call : typeof obj.fn === 'string' ? obj.fn : undefined
    if (fnName) {
      const nextDepth = depth + 1
      if (nextDepth > MAX_A2UI_EXPR_DEPTH) {
        throw new A2uiEvalError(
          'EXPR_MAX_DEPTH_EXCEEDED',
          `A2UI expression nesting depth exceeds maximum of ${MAX_A2UI_EXPR_DEPTH}`,
        )
      }
      if (FORBIDDEN_IDENTIFIERS.has(fnName)) {
        throw new A2uiEvalError('FORBIDDEN_IDENTIFIER', `Forbidden identifier '${fnName}' in A2UI function call`)
      }
      const fn = Object.prototype.hasOwnProperty.call(BUILTIN_FUNCTIONS, fnName)
        ? BUILTIN_FUNCTIONS[fnName]
        : undefined
      if (!fn) {
        throw new A2uiEvalError('UNKNOWN_FUNCTION', `Unknown or disallowed A2UI function '${fnName}'`)
      }
      const rawArgs = Array.isArray(obj.args) ? obj.args : []
      const evaluatedArgs = rawArgs.map((arg) => evaluateA2uiValue(arg, dataModel, nextDepth))
      return fn(...evaluatedArgs)
    }
  }

  return value
}
