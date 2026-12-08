<script setup lang="ts">
import { computed, type Component } from 'vue'
import {
  Award,
  BarChart3,
  BookOpen,
  Briefcase,
  Code2,
  Coins,
  Container,
  Cpu,
  Database,
  Factory,
  FileSpreadsheet,
  FileText,
  FlaskConical,
  Globe,
  GraduationCap,
  HeartPulse,
  Landmark,
  Languages,
  Layers,
  LayoutGrid,
  Megaphone,
  Microscope,
  PackageCheck,
  Palette,
  PenTool,
  Presentation,
  Receipt,
  Scale,
  ShieldCheck,
  ShoppingBag,
  Sparkles,
  Stethoscope,
  Store,
  TrendingUp,
  Users,
  Wrench,
} from 'lucide-vue-next'

const props = withDefaults(
  defineProps<{
    name: string
    category?: string
    tags?: string[]
    id?: string
    size?: number
  }>(),
  {
    category: '',
    tags: () => [],
    id: '',
    size: 40,
  },
)

interface PaletteStyle {
  bg: string
  fg: string
  ring: string
}

const CATEGORY_PALETTES: Array<[string, PaletteStyle]> = [
  ['软件研发', { bg: 'linear-gradient(135deg, #2563eb 0%, #4f46e5 100%)', fg: '#ffffff', ring: 'rgba(59, 130, 246, 0.28)' }],
  ['办公文档', { bg: 'linear-gradient(135deg, #059669 0%, #0d9488 100%)', fg: '#ffffff', ring: 'rgba(16, 185, 129, 0.28)' }],
  ['财税与法务', { bg: 'linear-gradient(135deg, #b45309 0%, #d97706 100%)', fg: '#ffffff', ring: 'rgba(217, 119, 6, 0.28)' }],
  ['电商与新零售', { bg: 'linear-gradient(135deg, #ea580c 0%, #f97316 100%)', fg: '#ffffff', ring: 'rgba(249, 115, 22, 0.28)' }],
  ['新媒体', { bg: 'linear-gradient(135deg, #db2777 0%, #e11d48 100%)', fg: '#ffffff', ring: 'rgba(225, 29, 72, 0.28)' }],
  ['产品与交互', { bg: 'linear-gradient(135deg, #7c3aed 0%, #9333ea 100%)', fg: '#ffffff', ring: 'rgba(139, 92, 246, 0.28)' }],
  ['人力与组织', { bg: 'linear-gradient(135deg, #0284c7 0%, #0ea5e9 100%)', fg: '#ffffff', ring: 'rgba(14, 165, 233, 0.28)' }],
  ['制造质检', { bg: 'linear-gradient(135deg, #334155 0%, #475569 100%)', fg: '#ffffff', ring: 'rgba(71, 85, 105, 0.30)' }],
  ['金融投研', { bg: 'linear-gradient(135deg, #0f766e 0%, #15803d 100%)', fg: '#ffffff', ring: 'rgba(20, 184, 166, 0.28)' }],
  ['外贸跨境', { bg: 'linear-gradient(135deg, #1d4ed8 0%, #0284c7 100%)', fg: '#ffffff', ring: 'rgba(37, 99, 235, 0.28)' }],
  ['教育科研', { bg: 'linear-gradient(135deg, #4338ca 0%, #6366f1 100%)', fg: '#ffffff', ring: 'rgba(99, 102, 241, 0.28)' }],
  ['医疗健康', { bg: 'linear-gradient(135deg, #0d9488 0%, #10b981 100%)', fg: '#ffffff', ring: 'rgba(16, 185, 129, 0.28)' }],
]

const FALLBACK_PALETTES: PaletteStyle[] = CATEGORY_PALETTES.map(([, p]) => p)

function hashString(input: string): number {
  let h = 2166136261
  for (let i = 0; i < input.length; i += 1) {
    h ^= input.charCodeAt(i)
    h = Math.imul(h, 16777619)
  }
  return h >>> 0
}

const palette = computed<PaletteStyle>(() => {
  const cat = props.category || ''
  for (const [prefix, style] of CATEGORY_PALETTES) {
    if (cat.includes(prefix)) return style
  }
  const idx = hashString(props.id || props.name) % FALLBACK_PALETTES.length
  return FALLBACK_PALETTES[idx]
})

const iconComponent = computed<Component>(() => {
  const haystack = `${props.id} ${props.name} ${props.category} ${(props.tags || []).join(' ')}`.toLowerCase()

  // Legal, contracts, tax & finance
  if (/合同|法务|律师|合规|仲裁|劳动法|contract|legal|compliance|tender/.test(haystack)) return Scale
  if (/税|发票|tax|vat/.test(haystack)) return Receipt
  if (/会计|审计|财务|cpa|finance|accounting/.test(haystack)) return Landmark
  if (/投研|量化|基金|股票|金融|equity|vc|quant/.test(haystack)) return BarChart3

  // Engineering & DevOps
  if (/安全|渗透|owasp|security|privacy/.test(haystack)) return ShieldCheck
  if (/数据库|sql|postgres|sqlite|mysql/.test(haystack)) return Database
  if (/docker|k8s|kubernetes|devops|cicd|运维/.test(haystack)) return Container
  if (/测试|qa|xunit|playwright|testing/.test(haystack)) return FlaskConical
  if (/重构|技术债|refactor/.test(haystack)) return Wrench
  if (/vue|react|前端|css|typescript|ui|设计|交互|design/.test(haystack)) return Palette
  if (/架构|dotnet|go|rust|java|python|ai|算法|architecture/.test(haystack)) return Cpu
  if (/代码|开发|编程|code/.test(haystack)) return Code2

  // Office & Documents
  if (/excel|表格|台账|xlsx/.test(haystack)) return FileSpreadsheet
  if (/ppt|路演|汇报|pptx/.test(haystack)) return Presentation
  if (/word|pdf|公文|标书|纪要|sop|docx/.test(haystack)) return FileText

  // Business, Marketing, E-commerce & HR
  if (/电商|零售|店铺|选品|直播/.test(haystack)) return ShoppingBag
  if (/门店|渠道|招商/.test(haystack)) return Store
  if (/增长|运营|转化|销售|谈判/.test(haystack)) return TrendingUp
  if (/新媒体|文案|品牌|公关|营销|小红书|抖音/.test(haystack)) return Megaphone
  if (/创作|写作|剧本|内容/.test(haystack)) return PenTool
  if (/产品|prd|原型/.test(haystack)) return LayoutGrid
  if (/人力|hr|招聘|绩效|组织|行政/.test(haystack)) return Users
  if (/高管|战略|项目管理|pmo/.test(haystack)) return Briefcase

  // Manufacturing, Trade, Edu, Health
  if (/质检|检验|实验室|品控/.test(haystack)) return Microscope
  if (/制造|工厂|排产|lean/.test(haystack)) return Factory
  if (/供应链|采购|仓储|物流/.test(haystack)) return PackageCheck
  if (/翻译|本地化|多语/.test(haystack)) return Languages
  if (/外贸|跨境|出海|关务/.test(haystack)) return Globe
  if (/科研|学术|论文|专利|知识产权/.test(haystack)) return GraduationCap
  if (/教育|培训|课程|学习/.test(haystack)) return BookOpen
  if (/医疗|健康|临床|药/.test(haystack)) return Stethoscope
  if (/心理|育儿|家装|生活|营养/.test(haystack)) return HeartPulse
  if (/激励|奖|荣誉/.test(haystack)) return Award

  const pool: Component[] = [Layers, Sparkles, Coins, Briefcase, Code2]
  return pool[hashString(props.id || props.name) % pool.length]
})
</script>

<template>
  <div
    class="expert-avatar"
    :style="{
      width: `${size}px`,
      height: `${size}px`,
      background: palette.bg,
      color: palette.fg,
      boxShadow: `0 4px 12px -2px ${palette.ring}, inset 0 1px 0 rgba(255, 255, 255, 0.24)`,
    }"
    aria-hidden="true"
  >
    <component :is="iconComponent" :size="Math.round(size * 0.48)" :stroke-width="2" />
  </div>
</template>

<style scoped>
.expert-avatar {
  border-radius: 11px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  position: relative;
  overflow: hidden;
  border: 1px solid rgba(255, 255, 255, 0.14);
}
</style>
