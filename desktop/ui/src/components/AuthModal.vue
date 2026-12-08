<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { Eye, EyeOff, Smartphone, Mail, KeyRound, X } from 'lucide-vue-next'
import { useAppStore } from '@/stores/app'
import { useAuthStore } from '@/stores/auth'

const appStore = useAppStore()
const authStore = useAuthStore()

const mode = ref<'login' | 'register' | 'reset'>('login')
const loginMethod = ref<'password' | 'sms'>('password')
const registerChannel = ref<'phone' | 'email'>('phone')
const resetChannel = ref<'phone' | 'email'>('phone')

const accountInput = ref('')
const phone = ref('')
const email = ref('')
const password = ref('')
const showPassword = ref(false)
const displayName = ref('')
const otpCode = ref('')
const countdown = ref(0)

let countdownTimer: ReturnType<typeof setInterval> | null = null
let backdropPointerDown = false

const smsRegAllowed = computed(() => Boolean(authStore.registrationConfig.smsRegistrationEnabled))
const emailRegAllowed = computed(() => authStore.registrationConfig.emailRegistrationEnabled !== false)
const smsLoginAllowed = computed(
  () => Boolean(authStore.registrationConfig.smsLoginEnabled || authStore.registrationConfig.smsRegistrationEnabled),
)

watch(
  () => appStore.authModalOpen,
  (open) => {
    if (open) {
      authStore.authError = null
      void authStore.fetchRegistrationConfig().then(() => {
        syncAllowedChannels()
      })
      syncAllowedChannels()
    }
  },
)

function syncAllowedChannels(): void {
  if (smsRegAllowed.value && !emailRegAllowed.value) {
    registerChannel.value = 'phone'
  } else if (!smsRegAllowed.value && emailRegAllowed.value) {
    registerChannel.value = 'email'
  } else if (smsRegAllowed.value) {
    registerChannel.value = 'phone'
  }

  if (!smsLoginAllowed.value && loginMethod.value === 'sms') {
    loginMethod.value = 'password'
  }

  resetChannel.value = smsLoginAllowed.value ? 'phone' : 'email'
}

function startCountdown(seconds = 60): void {
  stopCountdown()
  countdown.value = seconds
  countdownTimer = setInterval(() => {
    if (countdown.value <= 1) {
      stopCountdown()
      countdown.value = 0
    } else {
      countdown.value -= 1
    }
  }, 1000)
}

function stopCountdown(): void {
  if (countdownTimer !== null) {
    clearInterval(countdownTimer)
    countdownTimer = null
  }
}

onBeforeUnmount(() => {
  stopCountdown()
})

function switchMode(nextMode: 'login' | 'register' | 'reset'): void {
  mode.value = nextMode
  authStore.authError = null
  otpCode.value = ''
  showPassword.value = false
  syncAllowedChannels()
}

function onBackdropPointerDown(e: PointerEvent): void {
  backdropPointerDown = e.target === e.currentTarget
}

function onBackdropPointerUp(e: PointerEvent): void {
  if (backdropPointerDown && e.target === e.currentTarget) {
    appStore.authModalOpen = false
  }
  backdropPointerDown = false
}

function onOtpInput(e: Event): void {
  const input = e.target as HTMLInputElement
  const digitsOnly = input.value.replace(/\D+/g, '').slice(0, 6)
  otpCode.value = digitsOnly
  if (input.value !== digitsOnly) {
    input.value = digitsOnly
  }
}

async function handleSendCode(): Promise<void> {
  if (countdown.value > 0 || authStore.codeSending) return

  if (mode.value === 'login' && loginMethod.value === 'sms') {
    if (!phone.value.trim()) {
      authStore.authError = '请先输入手机号码'
      return
    }
    const ok = await authStore.sendSmsCode(phone.value, 'login')
    if (ok) startCountdown(60)
    return
  }

  if (mode.value === 'register') {
    if (registerChannel.value === 'phone') {
      if (!phone.value.trim()) {
        authStore.authError = '请先输入手机号码'
        return
      }
      const ok = await authStore.sendSmsCode(phone.value, 'register')
      if (ok) startCountdown(60)
    } else {
      if (!email.value.trim()) {
        authStore.authError = '请先输入邮箱地址'
        return
      }
      const ok = await authStore.sendEmailCode(email.value, 'register')
      if (ok) startCountdown(60)
    }
    return
  }

  if (mode.value === 'reset') {
    if (resetChannel.value === 'phone') {
      if (!phone.value.trim()) {
        authStore.authError = '请先输入注册手机号'
        return
      }
      const ok = await authStore.sendSmsCode(phone.value, 'reset_password')
      if (ok) startCountdown(60)
    } else {
      if (!email.value.trim()) {
        authStore.authError = '请先输入注册邮箱'
        return
      }
      const ok = await authStore.sendEmailCode(email.value, 'reset_password')
      if (ok) startCountdown(60)
    }
  }
}

async function onSubmit(): Promise<void> {
  if (mode.value === 'login') {
    if (loginMethod.value === 'sms') {
      if (!phone.value.trim() || otpCode.value.length < 6) {
        authStore.authError = '请输入有效手机号与 6 位短信验证码'
        return
      }
      await authStore.loginWithSms(phone.value, otpCode.value)
    } else {
      if (!accountInput.value.trim() || !password.value) return
      await authStore.login(accountInput.value, password.value)
    }
    return
  }

  if (mode.value === 'register') {
    if (password.value.length < 8) {
      authStore.authError = '密码长度至少需要 8 位字符'
      return
    }
    if (registerChannel.value === 'phone') {
      if (!phone.value.trim() || otpCode.value.length < 6) {
        authStore.authError = '请输入手机号码并填写 6 位短信验证码'
        return
      }
      await authStore.register({
        phone: phone.value.trim(),
        smsCode: otpCode.value,
        password: password.value,
        displayName: displayName.value.trim() || undefined,
      })
    } else {
      if (!email.value.trim()) return
      if (authStore.registrationConfig.emailVerificationRequired && otpCode.value.length < 6) {
        authStore.authError = '请输入 6 位邮箱验证码'
        return
      }
      await authStore.register({
        email: email.value.trim(),
        emailCode: otpCode.value || undefined,
        password: password.value,
        displayName: displayName.value.trim() || undefined,
      })
    }
    return
  }

  if (mode.value === 'reset') {
    if (password.value.length < 8) {
      authStore.authError = '新密码长度至少需要 8 位字符'
      return
    }
    if (otpCode.value.length < 6) {
      authStore.authError = '请输入 6 位数字验证码'
      return
    }
    const ok =
      resetChannel.value === 'phone'
        ? await authStore.resetPassword({
            phone: phone.value.trim(),
            smsCode: otpCode.value,
            newPassword: password.value,
          })
        : await authStore.resetPassword({
            email: email.value.trim(),
            emailCode: otpCode.value,
            newPassword: password.value,
          })
    if (ok) {
      accountInput.value = resetChannel.value === 'phone' ? phone.value.trim() : email.value.trim()
      password.value = ''
      otpCode.value = ''
      loginMethod.value = 'password'
      mode.value = 'login'
    }
  }
}
</script>

<template>
  <Transition name="modal-pop">
    <div
      v-if="appStore.authModalOpen"
      class="modal-backdrop"
      @pointerdown="onBackdropPointerDown"
      @pointerup="onBackdropPointerUp"
    >
      <div class="modal-card liquid-glass" role="dialog" aria-modal="true" aria-labelledby="auth-dialog-title">
        <div class="modal-header">
          <div v-if="mode !== 'reset'" class="tab-group" role="tablist" aria-label="登录与注册切换">
            <button
              type="button"
              role="tab"
              :aria-selected="mode === 'login'"
              class="tab-btn"
              :class="{ active: mode === 'login' }"
              @click="switchMode('login')"
            >
              登录
            </button>
            <button
              v-if="authStore.registrationConfig.allowPublicRegistration !== false"
              type="button"
              role="tab"
              :aria-selected="mode === 'register'"
              class="tab-btn"
              :class="{ active: mode === 'register' }"
              @click="switchMode('register')"
            >
              注册
            </button>
          </div>
          <div v-else class="reset-heading">
            <KeyRound :size="15" />
            <span id="auth-dialog-title">找回并重置密码</span>
          </div>

          <button type="button" class="close-btn" aria-label="关闭窗口" @click="appStore.authModalOpen = false">
            <X :size="16" />
          </button>
        </div>

        <h2 v-if="mode !== 'reset'" id="auth-dialog-title" class="sr-only">
          {{ mode === 'login' ? '登录 WorkFunny' : '注册 WorkFunny 新账号' }}
        </h2>

        <!-- 子模式切换：密码登录 vs 手机验证码登录 -->
        <div v-if="mode === 'login' && smsLoginAllowed" class="submode-bar">
          <button
            type="button"
            class="submode-pill"
            :class="{ active: loginMethod === 'password' }"
            @click="
              loginMethod = 'password';
              authStore.authError = null
            "
          >
            <KeyRound :size="13" />
            <span>账号密码登录</span>
          </button>
          <button
            type="button"
            class="submode-pill"
            :class="{ active: loginMethod === 'sms' }"
            @click="
              loginMethod = 'sms';
              authStore.authError = null
            "
          >
            <Smartphone :size="13" />
            <span>手机验证码登录</span>
          </button>
        </div>

        <!-- 子模式切换：手机号注册 vs 邮箱注册 -->
        <div v-if="mode === 'register' && smsRegAllowed && emailRegAllowed" class="submode-bar">
          <button
            type="button"
            class="submode-pill"
            :class="{ active: registerChannel === 'phone' }"
            @click="
              registerChannel = 'phone';
              otpCode = '';
              authStore.authError = null
            "
          >
            <Smartphone :size="13" />
            <span>手机号注册</span>
          </button>
          <button
            type="button"
            class="submode-pill"
            :class="{ active: registerChannel === 'email' }"
            @click="
              registerChannel = 'email';
              otpCode = '';
              authStore.authError = null
            "
          >
            <Mail :size="13" />
            <span>邮箱注册</span>
          </button>
        </div>

        <!-- 子模式切换：找回密码（手机 vs 邮箱） -->
        <div v-if="mode === 'reset' && smsLoginAllowed" class="submode-bar">
          <button
            type="button"
            class="submode-pill"
            :class="{ active: resetChannel === 'phone' }"
            @click="
              resetChannel = 'phone';
              otpCode = '';
              authStore.authError = null
            "
          >
            <Smartphone :size="13" />
            <span>通过手机号找回</span>
          </button>
          <button
            type="button"
            class="submode-pill"
            :class="{ active: resetChannel === 'email' }"
            @click="
              resetChannel = 'email';
              otpCode = '';
              authStore.authError = null
            "
          >
            <Mail :size="13" />
            <span>通过邮箱找回</span>
          </button>
        </div>

        <form class="auth-form" @submit.prevent="onSubmit">
          <!-- 登录：账号密码模式（同时兼容手机号 / 邮箱 / 用户名） -->
          <div v-if="mode === 'login' && loginMethod === 'password'" class="field">
            <label for="wf-login-account">手机号 / 邮箱</label>
            <input
              id="wf-login-account"
              v-model="accountInput"
              name="username"
              type="text"
              autocomplete="username"
              autocapitalize="none"
              spellcheck="false"
              required
              placeholder="输入手机号、邮箱或用户名"
            />
          </div>

          <!-- 手机号输入（手机验证码登录 / 手机号注册 / 手机号找回密码） -->
          <div
            v-if="
              (mode === 'login' && loginMethod === 'sms') ||
              (mode === 'register' && registerChannel === 'phone') ||
              (mode === 'reset' && resetChannel === 'phone')
            "
            class="field"
          >
            <label for="wf-auth-phone">手机号码</label>
            <input
              id="wf-auth-phone"
              v-model="phone"
              name="phone"
              type="tel"
              inputmode="tel"
              autocomplete="tel"
              autocapitalize="none"
              spellcheck="false"
              required
              placeholder="请输入 11 位手机号（或 +852...）"
            />
          </div>

          <!-- 邮箱输入（邮箱注册 / 邮箱找回密码） -->
          <div
            v-if="(mode === 'register' && registerChannel === 'email') || (mode === 'reset' && resetChannel === 'email')"
            class="field"
          >
            <label for="wf-auth-email">邮箱地址</label>
            <input
              id="wf-auth-email"
              v-model="email"
              name="email"
              type="email"
              autocomplete="username"
              autocapitalize="none"
              spellcheck="false"
              required
              placeholder="name@example.com"
            />
          </div>

          <!-- 6 位验证码（遵循 sms-otp-form 规范：提示语置于输入框上方，单框 numeric + one-time-code） -->
          <div
            v-if="
              (mode === 'login' && loginMethod === 'sms') ||
              (mode === 'register' && registerChannel === 'phone') ||
              (mode === 'register' && registerChannel === 'email' && authStore.registrationConfig.emailVerificationRequired) ||
              mode === 'reset'
            "
            class="field"
          >
            <div class="field-label-row">
              <label for="wf-auth-otp">
                {{
                  (mode === 'register' && registerChannel === 'email') || (mode === 'reset' && resetChannel === 'email')
                    ? '邮箱验证码'
                    : '短信验证码'
                }}
              </label>
              <span id="wf-auth-otp-hint" class="field-hint">6 位数字，10 分钟内有效</span>
            </div>
            <div class="otp-row">
              <input
                id="wf-auth-otp"
                :value="otpCode"
                name="otp"
                type="text"
                inputmode="numeric"
                autocomplete="one-time-code"
                pattern="\d{6}"
                maxlength="6"
                aria-describedby="wf-auth-otp-hint"
                class="otp-input"
                required
                placeholder="000000"
                @input="onOtpInput"
              />
              <button
                type="button"
                class="send-code-btn"
                :disabled="countdown > 0 || authStore.codeSending"
                @click="handleSendCode"
              >
                {{
                  authStore.codeSending
                    ? '发送中…'
                    : countdown > 0
                      ? `${countdown}s 后重发`
                      : '获取验证码'
                }}
              </button>
            </div>
          </div>

          <!-- 昵称（注册可选） -->
          <div v-if="mode === 'register'" class="field">
            <label for="wf-reg-nickname">昵称（可选）</label>
            <input
              id="wf-reg-nickname"
              v-model="displayName"
              name="nickname"
              type="text"
              autocomplete="nickname"
              maxlength="64"
              :placeholder="registerChannel === 'phone' ? '留空将默认生成手机号脱敏昵称' : '你的显示名称'"
            />
          </div>

          <!-- 密码（密码登录 / 注册设置登录密码 / 重置新密码） -->
          <div v-if="!(mode === 'login' && loginMethod === 'sms')" class="field">
            <div class="field-label-row">
              <label for="wf-auth-password">
                {{ mode === 'reset' ? '设置新密码（至少 8 位）' : mode === 'register' ? '设置登录密码（至少 8 位）' : '登录密码' }}
              </label>
              <button
                v-if="mode === 'login'"
                type="button"
                class="link-btn"
                @click="switchMode('reset')"
              >
                忘记密码？
              </button>
            </div>
            <div class="password-wrap">
              <input
                id="wf-auth-password"
                v-model="password"
                name="password"
                :type="showPassword ? 'text' : 'password'"
                :autocomplete="mode === 'login' ? 'current-password' : 'new-password'"
                required
                :minlength="mode === 'login' ? 6 : 8"
                :placeholder="mode === 'login' ? '请输入密码' : '至少 8 位字符，支持后续手机号+密码登录'"
              />
              <button
                type="button"
                class="pwd-eye-btn"
                :aria-label="showPassword ? '隐藏密码' : '显示密码'"
                @click="showPassword = !showPassword"
              >
                <EyeOff v-if="showPassword" :size="15" />
                <Eye v-else :size="15" />
              </button>
            </div>
          </div>

          <div v-if="authStore.authError" class="form-error" role="alert">
            {{ authStore.authError }}
          </div>

          <button type="submit" class="submit-btn" :disabled="authStore.loading">
            {{
              authStore.loading
                ? '处理中…'
                : mode === 'login'
                  ? loginMethod === 'sms'
                    ? '验证并登录 WorkFunny'
                    : '登录 WorkFunny'
                  : mode === 'register'
                    ? '立即注册并领取新用户积分'
                    : '确认重置密码'
            }}
          </button>

          <div v-if="mode === 'reset'" class="footer-row">
            <button type="button" class="link-btn" @click="switchMode('login')">← 返回账号登录</button>
          </div>
        </form>
      </div>
    </div>
  </Transition>
</template>

<style scoped>
.sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

.modal-backdrop {
  position: fixed;
  inset: 0;
  background: rgba(0, 0, 0, 0.32);
  display: flex;
  align-items: center;
  justify-content: center;
  z-index: 50;
}

.modal-card {
  width: 416px;
  max-width: calc(100vw - 32px);
  border-radius: 18px;
  padding: 18px 22px 22px;
}

.modal-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 14px;
}

.reset-heading {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  font-size: 14px;
  font-weight: 600;
  color: var(--text-primary);
}

.tab-group {
  display: flex;
  gap: 4px;
  padding: 3px;
  border-radius: 10px;
  background: var(--bg-surface-hover);
}

.tab-btn {
  padding: 5px 16px;
  border-radius: 7px;
  font-size: 13px;
  font-weight: 500;
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease;
}

.tab-btn.active {
  background: var(--bg-surface);
  color: var(--text-primary);
}

.submode-bar {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 6px;
  padding: 3px;
  margin-bottom: 14px;
  border-radius: 10px;
  background: var(--bg-surface-hover);
}

.submode-pill {
  height: 31px;
  border-radius: 7px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text-secondary);
  transition: background 0.14s ease, color 0.14s ease;
}

.submode-pill.active {
  background: var(--bg-surface);
  color: var(--text-primary);
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.06);
}

.close-btn {
  width: 28px;
  height: 28px;
  border-radius: 8px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.close-btn:hover {
  background: var(--bg-surface-hover);
  color: var(--text-primary);
}

.auth-form {
  display: flex;
  flex-direction: column;
  gap: 13px;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 5px;
}

.field-label-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.field label {
  font-size: 12px;
  font-weight: 500;
  color: var(--text-secondary);
}

.field-hint {
  font-size: 11px;
  color: var(--text-tertiary, var(--text-secondary));
  opacity: 0.85;
}

.field input {
  height: 38px;
  padding: 0 11px;
  border-radius: 9px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface);
  color: var(--text-primary);
  outline: none;
  font-size: 13px;
  width: 100%;
  box-sizing: border-box;
}

.field input:focus {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px var(--accent-ring);
}

.otp-row {
  display: flex;
  gap: 8px;
  align-items: center;
}

.otp-input {
  flex: 1;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 15px !important;
  font-weight: 600;
  letter-spacing: 0.28em;
}

.send-code-btn {
  height: 38px;
  padding: 0 13px;
  border-radius: 9px;
  border: 1px solid var(--border-strong);
  background: var(--bg-surface-hover);
  color: var(--text-primary);
  font-size: 12.5px;
  font-weight: 500;
  white-space: nowrap;
  flex-shrink: 0;
  transition: background 0.14s ease, border-color 0.14s ease, opacity 0.14s ease;
}

.send-code-btn:hover:not(:disabled) {
  border-color: var(--accent);
  color: var(--accent);
}

.send-code-btn:disabled {
  opacity: 0.58;
  cursor: not-allowed;
}

.password-wrap {
  position: relative;
  display: flex;
  align-items: center;
}

.password-wrap input {
  padding-right: 36px;
}

.pwd-eye-btn {
  position: absolute;
  right: 6px;
  width: 28px;
  height: 28px;
  border-radius: 6px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-secondary);
}

.pwd-eye-btn:hover {
  color: var(--text-primary);
  background: var(--bg-surface-hover);
}

.link-btn {
  font-size: 12px;
  color: var(--accent);
  font-weight: 500;
}

.link-btn:hover {
  text-decoration: underline;
}

.form-error {
  padding: 8px 10px;
  border-radius: 8px;
  background: var(--danger-soft);
  color: var(--danger);
  font-size: 12px;
}

.submit-btn {
  height: 39px;
  margin-top: 3px;
  border-radius: 10px;
  background: var(--accent);
  color: var(--text-on-accent);
  font-size: 13.5px;
  font-weight: 600;
  transition: background 0.15s ease, opacity 0.15s ease;
}

.submit-btn:hover:not(:disabled) {
  background: var(--accent-hover);
}

.submit-btn:disabled {
  opacity: 0.6;
}

.footer-row {
  display: flex;
  justify-content: center;
  margin-top: 2px;
}
</style>
