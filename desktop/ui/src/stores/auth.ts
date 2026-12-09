import { defineStore } from 'pinia'
import { computed, ref } from 'vue'
import { rpc } from '@/bridge/rpc'
import type {
  BillingRedeemResult,
  BillingSummary,
  CustomerServiceContact,
  ModelInfo,
  RegistrationConfig,
  UserProfile,
} from '@/bridge/types'
import { useAppStore } from './app'
import { pickRecommendedModelId } from '@/utils/modelDisplay'

const MODEL_PREF_STORAGE_KEY = 'workfunny.modelPref'

function loadSavedModelPref(): { auto: boolean; modelId: string | null } {
  try {
    if (typeof localStorage === 'undefined') return { auto: true, modelId: null }
    const raw = localStorage.getItem(MODEL_PREF_STORAGE_KEY)
    if (!raw) return { auto: true, modelId: null }
    const parsed = JSON.parse(raw) as { auto?: boolean; modelId?: string | null }
    return {
      auto: parsed.auto !== false,
      modelId: typeof parsed.modelId === 'string' && parsed.modelId ? parsed.modelId : null,
    }
  } catch {
    return { auto: true, modelId: null }
  }
}

function persistModelPref(auto: boolean, modelId: string | null): void {
  try {
    if (typeof localStorage === 'undefined') return
    localStorage.setItem(MODEL_PREF_STORAGE_KEY, JSON.stringify({ auto, modelId }))
  } catch {
    // ignore storage errors
  }
}

export const useAuthStore = defineStore('auth', () => {
  const user = ref<UserProfile | null>(null)
  const billing = ref<BillingSummary>({
    planCode: 'free',
    planName: '个人免费版',
    expiresAt: null,
    creditsBalance: 0,
    checkedInToday: false,
    nextCheckinCredits: 100,
    monthlyCreditsLimit: 0,
  })
  const savedModelPref = loadSavedModelPref()
  const models = ref<ModelInfo[]>([])
  const autoModelMode = ref<boolean>(savedModelPref.auto)
  const selectedModelId = ref<string>(savedModelPref.modelId || 'glm-5.3-high')
  const registrationConfig = ref<RegistrationConfig>({
    emailRegistrationEnabled: true,
    emailVerificationRequired: false,
    smsRegistrationEnabled: false,
    smsLoginEnabled: false,
    activeSmsProvider: 'aliyun',
    allowPublicRegistration: true,
  })
  const loading = ref(false)
  const codeSending = ref(false)
  const checkinLoading = ref(false)
  const redeemLoading = ref(false)
  const customerContacts = ref<CustomerServiceContact[]>([])
  const authError = ref<string | null>(null)

  const isAuthenticated = computed(() => Boolean(user.value))

  let unsubBilling: (() => void) | null = null
  let unsubSessionInvalidated: (() => void) | null = null

  function handleSessionInvalidated(code?: string, message?: string): void {
    const wasLoggedIn = Boolean(user.value)
    user.value = null
    billing.value = {
      planCode: 'free',
      planName: '未登录',
      expiresAt: null,
      creditsBalance: 0,
      checkedInToday: false,
      nextCheckinCredits: 100,
      monthlyCreditsLimit: 0,
    }
    models.value = []
    const isDisabled = code === 'ACCOUNT_DISABLED'
    const displayMsg = isDisabled
      ? '该账号已被封禁或停用，请联系管理员'
      : (message && /封禁|停用/.test(message) ? message : '登录状态已失效，请重新登录')
    authError.value = displayMsg
    if (wasLoggedIn) {
      useAppStore().authModalOpen = true
      useAppStore().showToast(displayMsg)
    }
  }

  function isAuthInvalidError(err: unknown): boolean {
    const msg = err instanceof Error ? err.message : String(err ?? '')
    return /UNAUTHORIZED|ACCOUNT_DISABLED|Login expired|HTTP 401|401/i.test(msg)
  }

  async function init(): Promise<void> {
    unsubBilling?.()
    unsubBilling = rpc.on<BillingSummary>('billing.updated', (payload) => {
      if (payload && typeof payload.creditsBalance === 'number') {
        billing.value = { ...billing.value, ...payload }
      }
    })
    unsubSessionInvalidated?.()
    unsubSessionInvalidated = rpc.on<{ code?: string; message?: string }>('auth.sessionInvalidated', (payload) => {
      handleSessionInvalidated(payload?.code, payload?.message)
    })

    await Promise.allSettled([fetchRegistrationConfig(), fetchCurrentUser()])
    if (user.value) {
      await Promise.allSettled([refreshBilling(), fetchModels()])
    }
  }

  async function fetchRegistrationConfig(): Promise<void> {
    try {
      const cfg = await rpc.call<RegistrationConfig>('auth.getRegistrationConfig')
      if (cfg) {
        const emailReg = cfg.emailRegistrationEnabled !== false
        const smsReg = Boolean(cfg.smsRegistrationEnabled)
        registrationConfig.value = {
          emailRegistrationEnabled: emailReg,
          emailVerificationRequired: Boolean(cfg.emailVerificationRequired ?? cfg.requireEmailVerification),
          smsRegistrationEnabled: smsReg,
          smsLoginEnabled: Boolean(cfg.smsLoginEnabled ?? smsReg),
          activeSmsProvider: cfg.activeSmsProvider ?? 'aliyun',
          allowPublicRegistration: cfg.allowPublicRegistration ?? (emailReg || smsReg),
        }
      }
    } catch {
      // Keep safe defaults
    }
  }

  async function fetchCurrentUser(): Promise<void> {
    try {
      const res = await rpc.call<{ member?: UserProfile; user?: UserProfile } | UserProfile | null>('auth.me')
      if (!res) {
        user.value = null
        return
      }
      if ('member' in res && res.member) {
        user.value = res.member
      } else if ('user' in res && res.user) {
        user.value = res.user
      } else if ('id' in res && res.id) {
        user.value = res as UserProfile
      } else {
        user.value = null
      }
    } catch {
      user.value = null
    }
  }

  async function login(account: string, password: string): Promise<boolean> {
    loading.value = true
    authError.value = null
    try {
      const cleanAccount = account.trim()
      const res = await rpc.call<{
        member?: UserProfile
        user?: UserProfile
        creditsBalance?: number
        planCode?: string
      }>('auth.login', { email: cleanAccount, account: cleanAccount, password })

      user.value = res?.member ?? res?.user ?? { id: 'me', email: cleanAccount, displayName: cleanAccount.split('@')[0] }
      if (typeof res?.creditsBalance === 'number') {
        billing.value = { ...billing.value, creditsBalance: res.creditsBalance, planCode: res.planCode ?? billing.value.planCode }
      }
      await Promise.allSettled([refreshBilling(), fetchModels()])
      useAppStore().authModalOpen = false
      useAppStore().showToast(`欢迎回来，${user.value.displayName || user.value.phone || user.value.email}`)
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '登录失败，请检查账号或密码'
      return false
    } finally {
      loading.value = false
    }
  }

  async function loginWithSms(phone: string, smsCode: string): Promise<boolean> {
    loading.value = true
    authError.value = null
    try {
      const cleanPhone = phone.trim()
      const res = await rpc.call<{
        member?: UserProfile
        user?: UserProfile
        creditsBalance?: number
        planCode?: string
      }>('auth.loginSms', { phone: cleanPhone, smsCode: smsCode.trim() })

      user.value = res?.member ?? res?.user ?? { id: 'me', email: '', phone: cleanPhone, displayName: cleanPhone }
      if (typeof res?.creditsBalance === 'number') {
        billing.value = { ...billing.value, creditsBalance: res.creditsBalance, planCode: res.planCode ?? billing.value.planCode }
      }
      await Promise.allSettled([refreshBilling(), fetchModels()])
      useAppStore().authModalOpen = false
      useAppStore().showToast(`欢迎回来，${user.value.displayName || user.value.phone || 'WorkFunny 用户'}`)
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '验证码登录失败，请重试'
      return false
    } finally {
      loading.value = false
    }
  }

  async function sendSmsCode(phone: string, purpose: 'register' | 'login' | 'reset_password'): Promise<boolean> {
    codeSending.value = true
    authError.value = null
    try {
      await rpc.call('auth.sendSmsCode', { phone: phone.trim(), purpose })
      useAppStore().showToast('短信验证码已发送，请注意查收')
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '短信验证码发送失败'
      return false
    } finally {
      codeSending.value = false
    }
  }

  async function sendEmailCode(email: string, purpose: 'register' | 'reset_password'): Promise<boolean> {
    codeSending.value = true
    authError.value = null
    try {
      await rpc.call('auth.sendEmailCode', { email: email.trim(), purpose })
      useAppStore().showToast('邮箱验证码已发送，请查收邮件')
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '邮箱验证码发送失败'
      return false
    } finally {
      codeSending.value = false
    }
  }

  async function resetPassword(payload: {
    phone?: string
    smsCode?: string
    email?: string
    emailCode?: string
    newPassword: string
  }): Promise<boolean> {
    loading.value = true
    authError.value = null
    try {
      await rpc.call('auth.resetPassword', payload)
      useAppStore().showToast('密码已重置成功，请使用新密码登录')
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '密码重置失败，请检查验证码'
      return false
    } finally {
      loading.value = false
    }
  }

  async function register(payload: {
    email?: string
    phone?: string
    password: string
    displayName?: string
    emailCode?: string
    smsCode?: string
    verificationCode?: string
  }): Promise<boolean> {
    loading.value = true
    authError.value = null
    try {
      const reqBody = {
        email: payload.email?.trim() || undefined,
        phone: payload.phone?.trim() || undefined,
        password: payload.password,
        displayName: payload.displayName?.trim() || undefined,
        emailCode: (payload.emailCode ?? payload.verificationCode)?.trim() || undefined,
        smsCode: payload.smsCode?.trim() || undefined,
      }
      const res = await rpc.call<{
        member?: UserProfile
        user?: UserProfile
        creditsBalance?: number
        planCode?: string
      }>('auth.register', reqBody)

      const fallbackHandle = reqBody.phone || reqBody.email || 'User'
      user.value = res?.member ?? res?.user ?? {
        id: 'me',
        email: reqBody.email || '',
        phone: reqBody.phone || null,
        displayName: reqBody.displayName || fallbackHandle.split('@')[0],
      }
      if (typeof res?.creditsBalance === 'number') {
        billing.value = { ...billing.value, creditsBalance: res.creditsBalance, planCode: res.planCode ?? 'free' }
      }
      await Promise.allSettled([refreshBilling(), fetchModels()])
      useAppStore().authModalOpen = false
      useAppStore().showToast('注册成功，已发放新用户积分')
      return true
    } catch (err) {
      authError.value = err instanceof Error ? err.message : '注册失败，请稍后重试'
      return false
    } finally {
      loading.value = false
    }
  }

  async function logout(): Promise<void> {
    try {
      await rpc.call('auth.logout')
    } finally {
      user.value = null
      billing.value = {
        planCode: 'free',
        planName: '未登录',
        expiresAt: null,
        creditsBalance: 0,
        checkedInToday: false,
        nextCheckinCredits: 100,
        monthlyCreditsLimit: 0,
      }
      models.value = []
      useAppStore().showToast('已退出登录')
    }
  }

  async function refreshBilling(): Promise<void> {
    if (!user.value) return
    try {
      const summary = await rpc.call<BillingSummary>('billing.summary')
      if (summary && typeof summary.creditsBalance === 'number') {
        billing.value = summary
      }
    } catch (err) {
      if (isAuthInvalidError(err)) {
        handleSessionInvalidated(undefined, err instanceof Error ? err.message : undefined)
      }
    }
  }

  async function checkin(): Promise<void> {
    if (!user.value) {
      useAppStore().authModalOpen = true
      return
    }
    if (checkinLoading.value || billing.value.checkedInToday) return
    checkinLoading.value = true
    try {
      const res = await rpc.call<{ awardedCredits: number; newBalance: number; checkedInToday: boolean }>('billing.checkin')
      billing.value = {
        ...billing.value,
        creditsBalance: res.newBalance ?? billing.value.creditsBalance + (res.awardedCredits ?? 100),
        checkedInToday: res.checkedInToday ?? true,
      }
      useAppStore().showToast(`签到成功 +${res.awardedCredits ?? 100} 积分`)
    } catch (err) {
      const msg = err instanceof Error ? err.message : '签到失败'
      if (msg.includes('已签到')) {
        billing.value.checkedInToday = true
      }
      useAppStore().showToast(msg)
    } finally {
      checkinLoading.value = false
    }
  }

  async function redeemCode(rawCode: string): Promise<BillingRedeemResult> {
    if (!user.value) {
      useAppStore().authModalOpen = true
      throw new Error('请先登录账号后再兑换卡密')
    }
    const code = rawCode.trim()
    if (!code) {
      throw new Error('请输入卡密兑换码')
    }
    redeemLoading.value = true
    try {
      const res = await rpc.call<BillingRedeemResult>('billing.redeemCode', { code })
      if (typeof res?.newBalance === 'number') {
        billing.value = {
          ...billing.value,
          creditsBalance: res.newBalance,
        }
      }
      void refreshBilling()
      return res
    } finally {
      redeemLoading.value = false
    }
  }

  async function fetchCustomerService(): Promise<CustomerServiceContact[]> {
    try {
      const res = await rpc.call<CustomerServiceContact[]>('billing.customerService')
      if (Array.isArray(res)) {
        customerContacts.value = res.filter((c) => c.isActive !== false)
      }
    } catch {
      // Keep fallback contacts in UI when offline
    }
    return customerContacts.value
  }

  async function fetchModels(): Promise<void> {
    try {
      const res = await rpc.call<{ models?: ModelInfo[]; data?: ModelInfo[] } | ModelInfo[]>('billing.models')
      const list = Array.isArray(res) ? res : (res?.models ?? res?.data ?? [])
      models.value = list
      if (list.length > 0) {
        const currentValid = list.some((m) => m.id === selectedModelId.value && m.accessible !== false)
        if (autoModelMode.value || !currentValid) {
          selectedModelId.value = pickRecommendedModelId(list, selectedModelId.value)
        }
      }
    } catch (err) {
      if (isAuthInvalidError(err)) {
        handleSessionInvalidated(undefined, err instanceof Error ? err.message : undefined)
      }
    }
  }

  function enableAutoModel(): void {
    autoModelMode.value = true
    if (models.value.length > 0) {
      selectedModelId.value = pickRecommendedModelId(models.value, selectedModelId.value)
    }
    persistModelPref(true, selectedModelId.value)
  }

  function selectManualModel(modelId: string): void {
    if (!modelId) return
    autoModelMode.value = false
    selectedModelId.value = modelId
    persistModelPref(false, modelId)
  }

  return {
    user,
    billing,
    models,
    autoModelMode,
    selectedModelId,
    registrationConfig,
    loading,
    codeSending,
    checkinLoading,
    redeemLoading,
    customerContacts,
    authError,
    isAuthenticated,
    init,
    fetchRegistrationConfig,
    fetchCurrentUser,
    login,
    loginWithSms,
    sendSmsCode,
    sendEmailCode,
    resetPassword,
    register,
    logout,
    refreshBilling,
    checkin,
    redeemCode,
    fetchCustomerService,
    fetchModels,
    enableAutoModel,
    selectManualModel,
  }
})
