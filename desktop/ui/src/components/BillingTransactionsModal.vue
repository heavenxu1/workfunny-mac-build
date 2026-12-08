<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  AlertTriangle,
  CalendarCheck2,
  Check,
  ClipboardPaste,
  Coins,
  Copy,
  Cpu,
  Gem,
  Headset,
  History,
  Loader2,
  RefreshCw,
  Ticket,
  X,
} from 'lucide-vue-next'
import { rpc } from '@/bridge/rpc'
import { useAppStore, type BillingModalTab } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'
import type {
  BillingTransaction,
  BillingTransactionsPage,
  CustomerServiceContact,
  TurnUsageLog,
} from '@/bridge/types'

const appStore = useAppStore()
const authStore = useAuthStore()

const activeTab = ref<BillingModalTab>('redeem')
const historySubTab = ref<'cloud' | 'local'>('cloud')
const loading = ref(false)
const cloudItems = ref<BillingTransaction[]>([])
const cloudTotal = ref(0)
const localItems = ref<TurnUsageLog[]>([])
const cloudError = ref<string | null>(null)

const redeemCodeInput = ref('')
const redeemBanner = ref<{ kind: 'ok' | 'err'; text: string } | null>(null)
const copiedContactId = ref<string | null>(null)
let backdropPointerDown = false

const CREDIT_PACKS = [
  { code: 'pack_100k', name: '轻量尝鲜包', priceYuan: '9.9', credits: 100_000, bonusCredits: 10_000, featured: false },
  { code: 'pack_320k', name: '高频主力包', priceYuan: '29.9', credits: 320_000, bonusCredits: 50_000, featured: true },
  { code: 'pack_800k', name: '极客畅享包', priceYuan: '69.9', credits: 800_000, bonusCredits: 200_000, featured: false },
  { code: 'pack_2500k', name: '团队旗舰包', priceYuan: '199.0', credits: 2_500_000, bonusCredits: 800_000, featured: false },
]

const FALLBACK_CONTACTS: CustomerServiceContact[] = [
  {
    id: 'fallback-wx',
    channelType: 'wechat',
    accountName: 'WorkFunny 官方客服小助',
    accountIdVal: 'WF_Support_01',
    serviceHours: '09:00 - 22:00',
    instructions: '添加微信请备注【购买卡密】，转账后专席立即发送 16 位激活码。',
    isActive: true,
    sortOrder: 1,
  },
  {
    id: 'fallback-qq',
    channelType: 'qq',
    accountName: 'WorkFunny 商务与技术支持',
    accountIdVal: '384910284',
    serviceHours: '09:00 - 23:00',
    instructions: '支持个人购卡、企业对公结算与增值税专用发票开具。',
    isActive: true,
    sortOrder: 2,
  },
]

const displayContacts = computed<CustomerServiceContact[]>(() =>
  authStore.customerContacts.length > 0 ? authStore.customerContacts : FALLBACK_CONTACTS,
)

const balanceStatus = computed<'safe' | 'warn' | 'danger'>(() => {
  const bal = authStore.billing.creditsBalance
  if (!authStore.isAuthenticated) return 'safe'
  if (bal <= 500) return 'danger'
  if (bal <= 2000) return 'warn'
  return 'safe'
})

watch(
  () => [appStore.billingModalOpen, appStore.billingModalTab] as const,
  ([open, tab]) => {
    if (open) {
      activeTab.value = tab
      redeemBanner.value = null
      void loadData()
    }
  },
)

function selectTab(tab: BillingModalTab): void {
  activeTab.value = tab
  appStore.billingModalTab = tab
}

function onBackdropPointerDown(e: PointerEvent): void {
  backdropPointerDown = e.target === e.currentTarget
}

function onBackdropPointerUp(e: PointerEvent): void {
  if (backdropPointerDown && e.target === e.currentTarget) {
    appStore.billingModalOpen = false
  }
  backdropPointerDown = false
}

async function loadData(): Promise<void> {
  loading.value = true
  cloudError.value = null
  try {
    const localPromise = rpc.call<TurnUsageLog[]>('billing.localUsage', { limit: 60 }).catch(() => [] as TurnUsageLog[])
    const cloudPromise = authStore.isAuthenticated
      ? rpc.call<BillingTransactionsPage>('billing.transactions', { limit: 30, offset: 0 })
      : Promise.resolve({ items: [], total: 0 } as BillingTransactionsPage)

    const [localRes, cloudRes] = await Promise.all([
      localPromise,
      cloudPromise.catch((err) => {
        cloudError.value = err instanceof Error ? err.message : '拉取云端流水失败'
        return { items: [], total: 0 } as BillingTransactionsPage
      }),
      authStore.fetchCustomerService(),
      authStore.isAuthenticated ? authStore.refreshBilling() : Promise.resolve(),
    ])

    localItems.value = Array.isArray(localRes) ? localRes : []
    cloudItems.value = Array.isArray(cloudRes?.items) ? cloudRes.items : []
    cloudTotal.value = cloudRes?.total ?? cloudItems.value.length
  } finally {
    loading.value = false
  }
}

async function pasteRedeemCode(): Promise<void> {
  try {
    const text = await navigator.clipboard.readText()
    if (text && text.trim()) {
      redeemCodeInput.value = text.trim().toUpperCase()
      redeemBanner.value = null
    }
  } catch {
    appStore.showToast('请使用 Ctrl+V 粘贴卡密')
  }
}

async function submitRedeem(): Promise<void> {
  const code = redeemCodeInput.value.trim().toUpperCase()
  if (!code || authStore.redeemLoading) return
  if (!authStore.isAuthenticated) {
    appStore.billingModalOpen = false
    appStore.authModalOpen = true
    appStore.showToast('请先登录账号后再激活卡密')
    return
  }

  redeemBanner.value = null
  try {
    const res = await authStore.redeemCode(code)
    redeemCodeInput.value = ''
    const titleSuffix = res.title ? `（${res.title}）` : ''
    redeemBanner.value = {
      kind: 'ok',
      text: `兑换成功${titleSuffix}！已到账 +${res.creditsAdded.toLocaleString()} 积分，当前可用余额 ${res.newBalance.toLocaleString()} 积分。`,
    }
    appStore.showToast(`卡密激活成功 +${res.creditsAdded.toLocaleString()} 积分`)
    void loadData()
  } catch (err) {
    redeemBanner.value = {
      kind: 'err',
      text: err instanceof Error ? err.message : '卡密激活失败，请核对兑换码是否正确',
    }
  }
}

function copyContactAccount(c: CustomerServiceContact): void {
  navigator.clipboard
    ?.writeText(c.accountIdVal)
    .then(() => {
      copiedContactId.value = c.id
      appStore.showToast(`已复制客服账号：${c.accountIdVal}`)
      window.setTimeout(() => {
        if (copiedContactId.value === c.id) copiedContactId.value = null
      }, 1800)
    })
    .catch(() => {})
}

function formatTxType(txType: string): string {
  const map: Record<string, string> = {
    signup_bonus: '注册赠送',
    daily_checkin: '每日签到',
    subscription_grant: '套餐发放',
    topup: '积分充值',
    redemption_code: '卡密兑换',
    model_usage: '模型消耗',
    refund: '退还积分',
    manual_recharge: '人工充值',
    manual_reversal: '人工冲正',
    credit_expired: '到期核销',
    credit_rescale: '汇率重算',
  }
  return map[txType] || txType
}

function formatTime(iso: string): string {
  try {
    const d = new Date(iso)
    return `${d.getMonth() + 1}/${d.getDate()} ${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`
  } catch {
    return iso
  }
}
</script>

<template>
  <Transition name="modal-pop">
    <div
      v-if="appStore.billingModalOpen"
      class="modal-backdrop"
      @pointerdown="onBackdropPointerDown"
      @pointerup="onBackdropPointerUp"
    >
      <div class="modal-card liquid-glass">
        <!-- Header with Live Balance & Checkin -->
        <div class="modal-header">
          <div class="title-wrap">
            <div class="header-coin">
              <Coins :size="18" />
            </div>
            <div>
              <h2 class="modal-title">积分充值、卡密兑换与账单中心</h2>
              <p class="modal-sub">
                可用余额：<strong class="balance-num">{{ authStore.billing.creditsBalance.toLocaleString() }}</strong> 积分
                <span class="plan-chip">{{ authStore.billing.planName || '个人版' }}</span>
                <span
                  v-if="authStore.billing.nearestLotExpiresAt && (authStore.billing.nearestLotCredits ?? 0) > 0"
                  class="lot-hint"
                >
                  · 最近到期 {{ authStore.billing.nearestLotCredits?.toLocaleString() }} 积分
                </span>
              </p>
            </div>
          </div>

          <div class="header-actions">
            <button
              v-if="authStore.isAuthenticated"
              type="button"
              class="checkin-pill"
              :disabled="authStore.billing.checkedInToday || authStore.checkinLoading"
              @click="authStore.checkin().then(() => loadData())"
            >
              <CalendarCheck2 :size="13" />
              <span>{{ authStore.billing.checkedInToday ? '今日已签到' : `签到 +${authStore.billing.nextCheckinCredits || 100}` }}</span>
            </button>
            <button type="button" class="icon-btn" title="刷新账务数据" @click="loadData">
              <RefreshCw :size="14" :class="{ spin: loading }" />
            </button>
            <button type="button" class="icon-btn" aria-label="关闭窗口" @click="appStore.billingModalOpen = false">
              <X :size="16" />
            </button>
          </div>
        </div>

        <!-- Low-balance or expiring-soon alert -->
        <div v-if="balanceStatus !== 'safe'" class="balance-alert" :class="balanceStatus">
          <AlertTriangle :size="14" />
          <span>
            {{
              balanceStatus === 'danger'
                ? '当前可用积分已不足 500，对话生成可能随时中断，请及时激活卡密或联系客服充值。'
                : '当前可用积分偏低（≤ 2,000），建议提前准备充值卡密以免打断工作流。'
            }}
          </span>
          <button v-if="activeTab !== 'redeem'" type="button" class="alert-link" @click="selectTab('redeem')">
            去兑换 →
          </button>
        </div>

        <!-- Primary Navigation Tabs -->
        <div class="seg-tabs">
          <button
            type="button"
            class="seg-btn"
            :class="{ active: activeTab === 'redeem' }"
            @click="selectTab('redeem')"
          >
            <Ticket :size="13.5" />
            <span>卡密激活兑换</span>
          </button>
          <button
            type="button"
            class="seg-btn"
            :class="{ active: activeTab === 'packs' }"
            @click="selectTab('packs')"
          >
            <Gem :size="13.5" />
            <span>积分档位说明</span>
          </button>
          <button
            type="button"
            class="seg-btn"
            :class="{ active: activeTab === 'service' }"
            @click="selectTab('service')"
          >
            <Headset :size="13.5" />
            <span>专属客服购卡</span>
          </button>
          <button
            type="button"
            class="seg-btn"
            :class="{ active: activeTab === 'history' }"
            @click="selectTab('history')"
          >
            <History :size="13.5" />
            <span>收支与消耗明细</span>
          </button>
        </div>

        <!-- Tab 1: Card Key Redeem -->
        <div v-if="activeTab === 'redeem'" class="panel-body redeem-panel">
          <div class="redeem-card">
            <div class="redeem-head">
              <Ticket :size="17" class="accent-icon" />
              <span>输入官方充值卡密即时激活</span>
            </div>
            <p class="redeem-desc">
              请输入通过官方客服采购、企业批量分发或活动获取的 16 位卡密兑换码（形如
              <code>WF-XXXX-XXXX-XXXX</code>），积分秒级直达当前账号，购买积分自到账起 <strong>365 天超长有效</strong>。
            </p>

            <form class="redeem-form" @submit.prevent="submitRedeem">
              <div class="code-input-wrap">
                <input
                  :value="redeemCodeInput"
                  type="text"
                  class="code-input"
                  placeholder="WF-XXXX-XXXX-XXXX"
                  aria-label="卡密兑换码"
                  maxlength="32"
                  autocomplete="off"
                  spellcheck="false"
                  @input="redeemCodeInput = ($event.target as HTMLInputElement).value.toUpperCase()"
                />
                <button
                  type="button"
                  class="paste-btn"
                  title="从剪贴板粘贴卡密"
                  @click="pasteRedeemCode"
                >
                  <ClipboardPaste :size="13" />
                  <span>粘贴</span>
                </button>
              </div>
              <button
                type="submit"
                class="redeem-submit-btn"
                :disabled="authStore.redeemLoading || !redeemCodeInput.trim()"
              >
                <Loader2 v-if="authStore.redeemLoading" :size="14" class="spin" />
                <span>{{ authStore.redeemLoading ? '正在核销…' : '立即激活兑换' }}</span>
              </button>
            </form>

            <div v-if="redeemBanner" class="redeem-feedback" :class="redeemBanner.kind">
              {{ redeemBanner.text }}
            </div>
          </div>

          <div class="redeem-footer-row">
            <span>还没有充值卡密？按 <strong>500 积分 = 1 元</strong> 透明计价，无隐形扣费。</span>
            <div class="redeem-footer-links">
              <button type="button" class="link-pill" @click="selectTab('packs')">查看档位价格</button>
              <button type="button" class="link-pill primary" @click="selectTab('service')">联系官方客服购卡 →</button>
            </div>
          </div>
        </div>

        <!-- Tab 2: Credit Packs & Pricing -->
        <div v-else-if="activeTab === 'packs'" class="panel-body packs-panel">
          <div class="pricing-rule-bar">
            <Gem :size="14" class="accent-icon" />
            <span>
              <strong>透明计价：1 积分 = 0.002 元（500 积分 = 1 元）</strong> · 购买积分 12 个月有效，赠送积分 14 天有效。
            </span>
          </div>

          <div class="packs-grid">
            <div
              v-for="pack in CREDIT_PACKS"
              :key="pack.code"
              class="pack-card"
              :class="{ featured: pack.featured }"
            >
              <div class="pack-top">
                <div class="pack-name-row">
                  <span class="pack-name">{{ pack.name }}</span>
                  <span v-if="pack.featured" class="pack-badge">超值推荐</span>
                </div>
                <div class="pack-credits">
                  {{ (pack.credits + pack.bonusCredits).toLocaleString() }}
                  <small>积分</small>
                </div>
                <div class="pack-bonus">
                  含加赠 +{{ pack.bonusCredits.toLocaleString() }} 积分
                </div>
              </div>
              <div class="pack-bottom">
                <span class="pack-price">¥{{ pack.priceYuan }}</span>
                <button type="button" class="pack-buy-btn" @click="selectTab('service')">
                  联系客服购卡
                </button>
              </div>
            </div>
          </div>
        </div>

        <!-- Tab 3: Official Customer Service & Corporate Invoice -->
        <div v-else-if="activeTab === 'service'" class="panel-body service-panel">
          <div class="service-intro-card">
            <div class="service-head">
              <span class="service-title">官方专席客服 · 秒发卡密与企业对公支持</span>
              <span class="service-hours-pill">7×14h 在线响应</span>
            </div>
            <p class="service-desc">
              支持<strong>个人购买充值卡密、团队批量采购专属卡密、企业对公转账及开具增值税专用发票</strong>。点击下方复制按钮即可添加专席客服：
            </p>

            <div class="contacts-grid">
              <div v-for="c in displayContacts" :key="c.id" class="contact-card">
                <div class="contact-main">
                  <div class="contact-channel">
                    <span class="channel-badge" :class="c.channelType">
                      {{ c.channelType === 'wechat' ? '官方微信' : c.channelType === 'qq' ? '官方 QQ' : c.channelType }}
                    </span>
                    <code class="contact-id selectable-text">{{ c.accountIdVal }}</code>
                  </div>
                  <div class="contact-sub">
                    {{ c.accountName }}
                    <template v-if="c.serviceHours"> · 服务时间 {{ c.serviceHours }}</template>
                  </div>
                  <div v-if="c.instructions" class="contact-note">{{ c.instructions }}</div>
                </div>
                <button
                  type="button"
                  class="copy-contact-btn"
                  :class="{ copied: copiedContactId === c.id }"
                  @click="copyContactAccount(c)"
                >
                  <Check v-if="copiedContactId === c.id" :size="13" />
                  <Copy v-else :size="13" />
                  <span>{{ copiedContactId === c.id ? '已复制' : '复制账号' }}</span>
                </button>
              </div>
            </div>

            <div class="service-steps">
              <span>① 复制添加官方专席</span>
              <span>→</span>
              <span>② 选择档位或对公转账</span>
              <span>→</span>
              <span>③ 获取 16 位卡密并激活</span>
              <span>→</span>
              <span>④ 按需开具合规发票</span>
            </div>
          </div>
        </div>

        <!-- Tab 4: Cloud Billing & Local Step Token History -->
        <div v-else class="panel-body history-panel">
          <div class="history-subbar">
            <button
              type="button"
              class="sub-pill"
              :class="{ active: historySubTab === 'cloud' }"
              @click="historySubTab = 'cloud'"
            >
              <span>云端收支流水 ({{ cloudTotal }})</span>
            </button>
            <button
              type="button"
              class="sub-pill"
              :class="{ active: historySubTab === 'local' }"
              @click="historySubTab = 'local'"
            >
              <Cpu :size="12" />
              <span>本地每步 Token 明细 ({{ localItems.length }})</span>
            </button>
          </div>

          <div class="ledger-body">
            <div v-if="loading" class="empty-state">
              <Loader2 :size="18" class="spin" />
              <span>正在加载账单流水…</span>
            </div>

            <template v-else-if="historySubTab === 'cloud'">
              <div v-if="!authStore.isAuthenticated" class="empty-state">登录后可查看云端实时积分收支流水。</div>
              <div v-else-if="cloudError" class="empty-state err">{{ cloudError }}</div>
              <div v-else-if="cloudItems.length === 0" class="empty-state">暂无云端流水记录。</div>
              <div v-else class="tx-list">
                <div v-for="tx in cloudItems" :key="tx.id" class="tx-row">
                  <div class="tx-main">
                    <div class="tx-title-row">
                      <span class="tx-type">{{ formatTxType(tx.txType) }}</span>
                      <span v-if="tx.modelId" class="tx-model">{{ tx.modelId }}</span>
                      <span class="tx-time">{{ formatTime(tx.createdAt) }}</span>
                    </div>
                    <div class="tx-meta">
                      <span v-if="tx.remark">{{ tx.remark }}</span>
                      <span v-if="tx.promptTokens != null || tx.completionTokens != null">
                        输入 {{ tx.promptTokens ?? 0 }} / 输出 {{ tx.completionTokens ?? 0 }} tok
                      </span>
                    </div>
                  </div>
                  <div class="tx-amount-col">
                    <div class="tx-amount" :class="{ plus: tx.amount > 0, minus: tx.amount < 0 }">
                      {{ tx.amount > 0 ? `+${tx.amount.toLocaleString()}` : tx.amount.toLocaleString() }}
                    </div>
                    <div class="tx-balance">余额 {{ tx.balanceAfter.toLocaleString() }}</div>
                  </div>
                </div>
              </div>
            </template>

            <template v-else>
              <div v-if="localItems.length === 0" class="empty-state">暂无本地推理消耗记录。</div>
              <div v-else class="tx-list">
                <div v-for="item in localItems" :key="item.id" class="tx-row">
                  <div class="tx-main">
                    <div class="tx-title-row">
                      <span class="tx-type">Step #{{ item.stepIndex }}</span>
                      <span class="tx-model">{{ item.modelId }}</span>
                      <span class="tx-time">{{ formatTime(item.createdAt) }}</span>
                    </div>
                    <div class="tx-meta">
                      <span>
                        In {{ item.promptTokens }} / Out {{ item.completionTokens }}
                        <template v-if="item.cachedTokens > 0">(Cache {{ item.cachedTokens }})</template>
                      </span>
                      <span>{{ item.durationMs }} ms · {{ item.tokPerSec }} tok/s</span>
                      <span v-if="item.toolNames.length > 0">工具: {{ item.toolNames.join(', ') }}</span>
                    </div>
                  </div>
                  <div class="tx-amount-col">
                    <div class="tx-amount minus">~{{ item.estimatedCredits }}</div>
                    <div class="tx-balance">预估积分</div>
                  </div>
                </div>
              </div>
            </template>
          </div>
        </div>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.modal-backdrop {
  position: fixed;
  inset: 0;
  background: rgba(8, 12, 18, 0.34);
  backdrop-filter: blur(2px);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 65;
}

.modal-card {
  width: 688px;
  max-width: calc(100vw - 32px);
  max-height: 85vh;
  border-radius: 18px;
  padding: 18px 20px 20px;
  display: flex;
  flex-direction: column;
  gap: 13px;
}

.modal-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

.title-wrap {
  display: flex;
  align-items: center;
  gap: 11px;
}

.header-coin {
  width: 36px;
  height: 36px;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.accent-icon {
  color: var(--accent);
  flex-shrink: 0;
}

.modal-title {
  margin: 0;
  font-size: 16px;
  font-weight: 600;
}

.modal-sub {
  margin: 3px 0 0;
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
  font-size: 12px;
  color: var(--text-secondary);
}

.balance-num {
  color: var(--accent);
  font-size: 13.5px;
  font-variant-numeric: tabular-nums;
}

.plan-chip {
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.lot-hint {
  color: var(--text-muted);
}

.header-actions {
  display: flex;
  align-items: center;
  gap: 6px;
}

.checkin-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 5px 10px;
  border-radius: 9px;
  font-size: 12px;
  font-weight: 600;
  background: var(--accent-soft);
  color: var(--accent);
  transition: background 0.14s ease, color 0.14s ease;
}

.checkin-pill:hover:not(:disabled) {
  background: var(--accent);
  color: var(--text-on-accent);
}

.checkin-pill:disabled {
  opacity: 0.6;
  cursor: default;
}

.icon-btn {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.icon-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.balance-alert {
  padding: 8px 12px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 12px;
  font-weight: 500;
}

.balance-alert.warn {
  background: rgba(245, 158, 11, 0.12);
  border: 1px solid rgba(245, 158, 11, 0.28);
  color: #d97706;
}

.balance-alert.danger {
  background: var(--danger-soft);
  border: 1px solid rgba(239, 68, 68, 0.28);
  color: var(--danger);
}

.alert-link {
  margin-left: auto;
  font-size: 12px;
  font-weight: 600;
  color: inherit;
  text-decoration: underline;
}

.seg-tabs {
  display: flex;
  gap: 4px;
  padding: 4px;
  border-radius: 11px;
  background: var(--bg-surface-hover);
}

.seg-btn {
  flex: 1;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  padding: 7px 10px;
  border-radius: 8px;
  font-size: 12.5px;
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease;
}

.seg-btn:hover {
  color: var(--text-primary);
}

.seg-btn.active {
  background: var(--bg-surface);
  color: var(--text-primary);
  font-weight: 600;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.05);
}

.panel-body {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-height: 280px;
}

/* Redeem Tab */
.redeem-card {
  padding: 22px 20px;
  border-radius: 14px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 12px;
}

.redeem-head {
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 15px;
  font-weight: 600;
}

.redeem-desc {
  margin: 0;
  font-size: 12.5px;
  line-height: 1.6;
  color: var(--text-secondary);
}

.redeem-desc code {
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--bg-surface-hover);
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 12px;
  color: var(--accent);
}

.redeem-form {
  display: flex;
  gap: 10px;
  margin-top: 2px;
}

.code-input-wrap {
  flex: 1;
  display: flex;
  align-items: center;
  padding-right: 6px;
  border-radius: 11px;
  border: 1.5px solid var(--border-strong);
  background: var(--bg-canvas);
  transition: border-color 0.15s ease, box-shadow 0.15s ease;
}

.code-input-wrap:focus-within {
  border-color: var(--accent);
  box-shadow: 0 0 0 3px var(--accent-ring);
}

.code-input {
  flex: 1;
  min-width: 0;
  height: 42px;
  padding: 0 14px;
  border: none;
  outline: none;
  background: transparent;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 15px;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--text-primary);
}

.code-input::placeholder {
  color: var(--text-muted);
  font-weight: 500;
}

.paste-btn {
  height: 30px;
  padding: 0 10px;
  border-radius: 7px;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 12px;
  color: var(--text-secondary);
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.paste-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.redeem-submit-btn {
  height: 44px;
  padding: 0 22px;
  border-radius: 11px;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 13.5px;
  font-weight: 600;
  white-space: nowrap;
  transition: background 0.15s ease, opacity 0.15s ease;
}

.redeem-submit-btn:hover:not(:disabled) {
  background: var(--accent-hover);
}

.redeem-submit-btn:disabled {
  opacity: 0.55;
  cursor: default;
}

.redeem-feedback {
  padding: 10px 12px;
  border-radius: 10px;
  font-size: 12.5px;
  font-weight: 500;
  line-height: 1.5;
}

.redeem-feedback.ok {
  background: var(--accent-soft);
  color: var(--accent);
}

.redeem-feedback.err {
  background: var(--danger-soft);
  color: var(--danger);
}

.redeem-footer-row {
  margin-top: auto;
  padding: 11px 14px;
  border-radius: 12px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 12px;
  color: var(--text-secondary);
}

.redeem-footer-links {
  display: flex;
  align-items: center;
  gap: 8px;
}

.link-pill {
  padding: 5px 11px;
  border-radius: 8px;
  font-size: 12px;
  font-weight: 500;
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.link-pill.primary {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.link-pill.primary:hover {
  background: var(--accent);
  color: var(--text-on-accent);
}

/* Packs Tab */
.pricing-rule-bar {
  padding: 9px 13px;
  border-radius: 10px;
  background: var(--accent-soft);
  color: var(--accent);
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 12px;
}

.packs-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.pack-card {
  padding: 14px 16px;
  border-radius: 13px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  justify-content: space-between;
  gap: 12px;
}

.pack-card.featured {
  border-color: var(--accent);
  box-shadow: 0 0 0 1.5px var(--accent-ring);
}

.pack-name-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}

.pack-name {
  font-size: 13.5px;
  font-weight: 600;
}

.pack-badge {
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 10.5px;
  font-weight: 600;
}

.pack-credits {
  margin-top: 6px;
  font-size: 21px;
  font-weight: 700;
  color: var(--accent);
  font-variant-numeric: tabular-nums;
}

.pack-credits small {
  font-size: 12px;
  font-weight: 500;
  margin-left: 3px;
}

.pack-bonus {
  margin-top: 2px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.pack-bottom {
  padding-top: 10px;
  border-top: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
}

.pack-price {
  font-size: 16px;
  font-weight: 700;
}

.pack-buy-btn {
  padding: 5px 12px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
}

.pack-buy-btn:hover {
  background: var(--accent);
  color: var(--text-on-accent);
}

/* Service Tab */
.service-intro-card {
  padding: 18px 18px;
  border-radius: 14px;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 13px;
}

.service-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.service-title {
  font-size: 14.5px;
  font-weight: 600;
}

.service-hours-pill {
  padding: 2px 9px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.service-desc {
  margin: 0;
  font-size: 12.5px;
  line-height: 1.6;
  color: var(--text-secondary);
}

.contacts-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.contact-card {
  padding: 12px 14px;
  border-radius: 12px;
  background: var(--bg-canvas);
  border: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.contact-main {
  flex: 1;
  min-width: 0;
}

.contact-channel {
  display: flex;
  align-items: center;
  gap: 6px;
}

.channel-badge {
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.contact-id {
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 13px;
  font-weight: 600;
}

.contact-sub {
  margin-top: 4px;
  font-size: 11.5px;
  color: var(--text-muted);
}

.contact-note {
  margin-top: 3px;
  font-size: 11px;
  color: var(--text-secondary);
}

.copy-contact-btn {
  flex-shrink: 0;
  height: 30px;
  padding: 0 10px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 12px;
  font-weight: 500;
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
  color: var(--text-primary);
}

.copy-contact-btn:hover {
  background: var(--bg-surface-hover);
  border-color: var(--border-strong);
}

.copy-contact-btn.copied {
  background: var(--accent-soft);
  border-color: var(--accent);
  color: var(--accent);
}

.service-steps {
  padding-top: 10px;
  border-top: 1px solid var(--border-subtle);
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  font-size: 12px;
  color: var(--text-muted);
}

/* History Tab */
.history-subbar {
  display: flex;
  align-items: center;
  gap: 6px;
}

.sub-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 4px 11px;
  border-radius: 999px;
  font-size: 12px;
  color: var(--text-secondary);
  background: var(--bg-surface);
  border: 1px solid var(--border-subtle);
}

.sub-pill.active {
  background: var(--accent-soft);
  border-color: var(--accent);
  color: var(--accent);
  font-weight: 600;
}

.ledger-body {
  flex: 1;
  min-height: 230px;
  max-height: 390px;
  overflow-y: auto;
  border-radius: 12px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-surface);
}

.empty-state {
  padding: 48px 16px;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  font-size: 13px;
  color: var(--text-muted);
}

.empty-state.err {
  color: var(--danger);
}

.tx-list {
  display: flex;
  flex-direction: column;
}

.tx-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 11px 14px;
  border-bottom: 1px solid var(--border-subtle);
}

.tx-row:last-child {
  border-bottom: none;
}

.tx-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.tx-title-row {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}

.tx-type {
  font-size: 13px;
  font-weight: 600;
  color: var(--text-primary);
}

.tx-model {
  font-size: 11px;
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--bg-surface-hover);
  color: var(--text-secondary);
  font-family: 'Cascadia Code', Consolas, monospace;
}

.tx-time {
  font-size: 11.5px;
  color: var(--text-muted);
}

.tx-meta {
  display: flex;
  gap: 10px;
  flex-wrap: wrap;
  font-size: 11.5px;
  color: var(--text-secondary);
}

.tx-amount-col {
  text-align: right;
  flex-shrink: 0;
}

.tx-amount {
  font-size: 14px;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
}

.tx-amount.plus {
  color: var(--accent);
}

.tx-amount.minus {
  color: var(--text-primary);
}

.tx-balance {
  font-size: 11px;
  color: var(--text-muted);
}

.spin {
  animation: spin 1s linear infinite;
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}
</style>
