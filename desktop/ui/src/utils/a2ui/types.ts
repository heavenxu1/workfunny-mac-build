export type A2uiValidationMode = 'Lenient' | 'Strict'

export type A2uiBuiltinComponentType =
  | 'Column'
  | 'Row'
  | 'Card'
  | 'Box'
  | 'Divider'
  | 'Spacer'
  | 'Text'
  | 'Heading'
  | 'Badge'
  | 'Code'
  | 'Markdown'
  | 'Image'
  | 'Icon'
  | 'Button'
  | 'TextField'
  | 'Checkbox'
  | 'Select'
  | 'Progress'
  | 'List'
  | 'KeyValue'

export interface A2uiComponentNode {
  id: string
  type: string
  props?: Record<string, unknown>
  children?: string[]
  child?: string
  text?: unknown
  visible?: unknown
}

export interface A2uiSurfacePayload {
  version?: string
  surfaceId: string
  rootId?: string
  root?: string
  title?: string
  mode?: A2uiValidationMode
  components: Record<string, A2uiComponentNode> | A2uiComponentNode[]
  dataModel?: Record<string, unknown>
  data?: Record<string, unknown>
  sourceTool?: string
}

export interface A2uiValidationIssue {
  code: string
  message: string
  componentId?: string
}

export interface A2uiResolvedNode {
  id: string
  type: A2uiBuiltinComponentType | 'Fallback'
  originalType: string
  props: Record<string, unknown>
  text?: string
  visible: boolean
  children: A2uiResolvedNode[]
  depth: number
}

export interface A2uiValidatedSurface {
  version: string
  surfaceId: string
  title?: string
  mode: A2uiValidationMode
  root: A2uiResolvedNode
  dataModel: Record<string, unknown>
  warnings: A2uiValidationIssue[]
}

export interface A2uiParseResult {
  ok: boolean
  surface?: A2uiValidatedSurface
  errors: A2uiValidationIssue[]
}
