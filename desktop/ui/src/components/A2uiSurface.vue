<script setup lang="ts">
import { computed, defineComponent, h, type PropType, type VNode } from 'vue'
import { Sparkles, AlertTriangle } from 'lucide-vue-next'
import {
  MAX_A2UI_TREE_DEPTH,
  isSafeA2uiImageUrl,
  parseAndValidateA2uiSurface,
  type A2uiResolvedNode,
  type A2uiValidationMode,
} from '@/utils/a2ui'
import { renderMarkdown } from '@/utils/markdown'

const props = withDefaults(
  defineProps<{
    payload: unknown
    mode?: A2uiValidationMode
  }>(),
  {
    mode: undefined,
  },
)

const emit = defineEmits<{
  (e: 'action', payload: { surfaceId: string; actionName: string; componentId: string; data?: unknown }): void
}>()

const parsed = computed(() => parseAndValidateA2uiSurface(props.payload, { mode: props.mode }))

const surfaceTitle = computed(() => {
  if (parsed.value.ok && parsed.value.surface?.title) {
    return parsed.value.surface.title
  }
  return '动态交互视图'
})

function handleAction(actionName: string, componentId: string, data?: unknown): void {
  if (!parsed.value.ok || !parsed.value.surface) return
  emit('action', {
    surfaceId: parsed.value.surface.surfaceId,
    actionName,
    componentId,
    data,
  })
}

const A2uiNodeView = defineComponent({
  name: 'A2uiNodeView',
  props: {
    node: {
      type: Object as PropType<A2uiResolvedNode>,
      required: true,
    },
    onAction: {
      type: Function as PropType<(actionName: string, componentId: string, data?: unknown) => void>,
      required: true,
    },
  },
  setup(nodeProps) {
    const renderNode = (node: A2uiResolvedNode): VNode | null => {
      if (!node.visible || node.depth > MAX_A2UI_TREE_DEPTH) {
        return null
      }

      const childVNodes = node.children
        .map((c) => renderNode(c))
        .filter((v): v is VNode => v !== null)

      const p = node.props

      switch (node.type) {
        case 'Column':
          return h('div', { class: 'a2ui-col', 'data-a2ui-id': node.id }, childVNodes)
        case 'Row':
          return h('div', { class: 'a2ui-row', 'data-a2ui-id': node.id }, childVNodes)
        case 'Card':
          return h('div', { class: 'a2ui-card', 'data-a2ui-id': node.id }, [
            typeof p.title === 'string' && p.title ? h('div', { class: 'a2ui-card-title' }, p.title) : null,
            ...childVNodes,
          ])
        case 'Box':
          return h('div', { class: 'a2ui-box', 'data-a2ui-id': node.id }, childVNodes)
        case 'Divider':
          return h('hr', { class: 'a2ui-divider', 'data-a2ui-id': node.id })
        case 'Spacer':
          return h('div', { class: 'a2ui-spacer', 'data-a2ui-id': node.id })
        case 'Heading':
          return h('h4', { class: 'a2ui-heading', 'data-a2ui-id': node.id }, node.text ?? '')
        case 'Text':
          return h('p', { class: 'a2ui-text', 'data-a2ui-id': node.id }, node.text ?? '')
        case 'Badge':
          return h(
            'span',
            {
              class: ['a2ui-badge', typeof p.variant === 'string' ? `variant-${p.variant}` : ''],
              'data-a2ui-id': node.id,
            },
            node.text ?? String(p.label ?? ''),
          )
        case 'Code':
          return h('pre', { class: 'a2ui-code', 'data-a2ui-id': node.id }, [
            h('code', {}, node.text ?? String(p.code ?? '')),
          ])
        case 'Markdown':
          return h('div', {
            class: 'a2ui-markdown markdown-body',
            'data-a2ui-id': node.id,
            innerHTML: renderMarkdown(node.text ?? String(p.content ?? '')),
          })
        case 'Image': {
          const src = typeof p.src === 'string' ? p.src : ''
          if (!isSafeA2uiImageUrl(src)) {
            return h('div', { class: 'a2ui-media-blocked', 'data-a2ui-id': node.id }, '已拦截不安全图片资源')
          }
          return h('img', {
            class: 'a2ui-image',
            src,
            alt: typeof p.alt === 'string' ? p.alt : 'AI 生成图片',
            'data-a2ui-id': node.id,
          })
        }
        case 'Icon':
          return h('span', { class: 'a2ui-icon', 'data-a2ui-id': node.id }, String(p.name ?? node.text ?? '•'))
        case 'Button':
          return h(
            'button',
            {
              type: 'button',
              class: ['a2ui-button', typeof p.variant === 'string' ? `variant-${p.variant}` : ''],
              disabled: Boolean(p.disabled),
              'data-a2ui-id': node.id,
              onClick: () =>
                nodeProps.onAction(
                  typeof p.action === 'string' ? p.action : 'click',
                  node.id,
                  p.payload,
                ),
            },
            node.text ?? String(p.label ?? '操作'),
          )
        case 'TextField':
          return h('label', { class: 'a2ui-field', 'data-a2ui-id': node.id }, [
            typeof p.label === 'string' ? h('span', { class: 'a2ui-field-label' }, p.label) : null,
            h('input', {
              class: 'a2ui-input',
              type: 'text',
              value: node.text ?? String(p.value ?? ''),
              placeholder: typeof p.placeholder === 'string' ? p.placeholder : '',
              readonly: true,
            }),
          ])
        case 'Checkbox':
          return h('label', { class: 'a2ui-checkbox', 'data-a2ui-id': node.id }, [
            h('input', {
              type: 'checkbox',
              checked: Boolean(p.checked),
              disabled: true,
            }),
            h('span', {}, node.text ?? String(p.label ?? '')),
          ])
        case 'Select':
          return h('div', { class: 'a2ui-select-readonly', 'data-a2ui-id': node.id }, [
            typeof p.label === 'string' ? h('span', { class: 'a2ui-field-label' }, p.label) : null,
            h('span', { class: 'a2ui-select-val' }, node.text ?? String(p.value ?? '')),
          ])
        case 'Progress': {
          const val = Math.max(0, Math.min(100, Number(p.value ?? 0)))
          return h('div', { class: 'a2ui-progress-wrap', 'data-a2ui-id': node.id }, [
            node.text ? h('span', { class: 'a2ui-progress-label' }, node.text) : null,
            h('div', { class: 'a2ui-progress-track' }, [
              h('div', { class: 'a2ui-progress-fill', style: { width: `${val}%` } }),
            ]),
          ])
        }
        case 'List':
          return h('div', { class: 'a2ui-list', 'data-a2ui-id': node.id }, childVNodes)
        case 'KeyValue':
          return h('div', { class: 'a2ui-kv', 'data-a2ui-id': node.id }, [
            h('span', { class: 'a2ui-kv-key' }, String(p.label ?? p.key ?? '')),
            h('span', { class: 'a2ui-kv-val' }, node.text ?? String(p.value ?? '')),
          ])
        case 'Fallback':
        default:
          return h(
            'div',
            { class: 'a2ui-fallback', 'data-a2ui-id': node.id },
            `[未识别组件: ${node.originalType}] ${node.text ?? ''}`,
          )
      }
    }

    return () => renderNode(nodeProps.node)
  },
})
</script>

<template>
  <section class="a2ui-surface-frame" data-a2ui-surface="true" aria-label="AI 生成交互界面">
    <header class="a2ui-surface-header">
      <span class="a2ui-ai-badge">
        <Sparkles :size="11" />
        <span>AI 生成</span>
      </span>
      <span class="a2ui-surface-title">{{ surfaceTitle }}</span>
      <span class="a2ui-surface-hint">非系统原生审批</span>
    </header>

    <div v-if="parsed.ok && parsed.surface" class="a2ui-surface-body">
      <A2uiNodeView :node="parsed.surface.root" :on-action="handleAction" />
    </div>

    <div v-else class="a2ui-surface-error" role="alert">
      <div class="a2ui-error-title">
        <AlertTriangle :size="14" />
        <span>A2UI 视图校验未通过，已安全拦截</span>
      </div>
      <ul class="a2ui-error-list">
        <li v-for="(err, idx) in parsed.errors" :key="`${err.code}-${idx}`">
          <code>{{ err.code }}</code>: {{ err.message }}
        </li>
      </ul>
    </div>
  </section>
</template>

<style scoped>
.a2ui-surface-frame {
  margin: 8px 0;
  border-radius: 12px;
  border: 1px dashed var(--accent-primary, #2c8f78);
  background: var(--bg-surface, rgba(255, 255, 255, 0.72));
  overflow: hidden;
}

.a2ui-surface-header {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 7px 12px;
  background: var(--bg-surface-hover, rgba(0, 0, 0, 0.03));
  border-bottom: 1px solid var(--border-subtle, rgba(0, 0, 0, 0.08));
  font-size: 12px;
}

.a2ui-ai-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 999px;
  background: var(--accent-primary, #2c8f78);
  color: #fff;
  font-weight: 600;
  font-size: 11px;
  flex-shrink: 0;
}

.a2ui-surface-title {
  font-weight: 600;
  color: var(--text-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.a2ui-surface-hint {
  margin-left: auto;
  font-size: 11px;
  color: var(--text-muted);
  flex-shrink: 0;
}

.a2ui-surface-body {
  padding: 12px;
}

.a2ui-surface-error {
  padding: 12px;
  color: var(--status-danger, #c62828);
  font-size: 12.5px;
}

.a2ui-error-title {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
  margin-bottom: 6px;
}

.a2ui-error-list {
  margin: 0;
  padding-left: 18px;
  font-size: 12px;
  color: var(--text-secondary);
}

.a2ui-col {
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.a2ui-row {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.a2ui-card {
  padding: 10px 12px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-elevated, rgba(255, 255, 255, 0.5));
  display: flex;
  flex-direction: column;
  gap: 8px;
}

.a2ui-card-title {
  font-weight: 600;
  font-size: 13px;
  color: var(--text-primary);
}

.a2ui-box {
  padding: 6px 8px;
  border-radius: 6px;
}

.a2ui-divider {
  border: 0;
  border-top: 1px solid var(--border-subtle);
  margin: 4px 0;
}

.a2ui-spacer {
  height: 8px;
}

.a2ui-heading {
  margin: 0;
  font-size: 14px;
  font-weight: 600;
  color: var(--text-primary);
}

.a2ui-text {
  margin: 0;
  font-size: 13px;
  line-height: 1.5;
  color: var(--text-primary);
}

.a2ui-badge {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  border: 1px solid var(--border-subtle);
}

.a2ui-code {
  margin: 0;
  padding: 8px 10px;
  border-radius: 6px;
  background: var(--bg-code, rgba(0, 0, 0, 0.06));
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 12px;
  overflow-x: auto;
}

.a2ui-image {
  max-width: 100%;
  max-height: 260px;
  border-radius: 8px;
  object-fit: contain;
}

.a2ui-media-blocked {
  padding: 6px 10px;
  border-radius: 6px;
  background: rgba(198, 40, 40, 0.08);
  color: var(--status-danger, #c62828);
  font-size: 12px;
}

.a2ui-button {
  padding: 5px 12px;
  border-radius: 7px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface-hover);
  color: var(--text-primary);
  font-size: 12.5px;
  cursor: pointer;
}

.a2ui-button:hover:not(:disabled) {
  border-color: var(--accent-primary, #2c8f78);
}

.a2ui-field {
  display: flex;
  flex-direction: column;
  gap: 4px;
  font-size: 12px;
}

.a2ui-field-label {
  color: var(--text-muted);
}

.a2ui-input {
  padding: 5px 8px;
  border-radius: 6px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
  color: var(--text-primary);
  font-size: 12.5px;
}

.a2ui-checkbox {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12.5px;
  color: var(--text-primary);
}

.a2ui-progress-wrap {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.a2ui-progress-label {
  font-size: 12px;
  color: var(--text-secondary);
}

.a2ui-progress-track {
  height: 6px;
  border-radius: 999px;
  background: var(--border-subtle);
  overflow: hidden;
}

.a2ui-progress-fill {
  height: 100%;
  background: var(--accent-primary, #2c8f78);
}

.a2ui-kv {
  display: flex;
  justify-content: space-between;
  gap: 12px;
  font-size: 12.5px;
  padding: 3px 0;
}

.a2ui-kv-key {
  color: var(--text-muted);
}

.a2ui-kv-val {
  color: var(--text-primary);
  font-weight: 500;
}

.a2ui-fallback {
  padding: 6px 8px;
  border-radius: 6px;
  border: 1px dashed var(--border-subtle);
  font-size: 12px;
  color: var(--text-muted);
}
</style>
