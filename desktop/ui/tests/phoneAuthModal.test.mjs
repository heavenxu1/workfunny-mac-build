import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const srcRoot = path.resolve(__dirname, '..', 'src')

test('AuthModal supports phone SMS registration, SMS login, phone+password login, and modern OTP autofill attributes', () => {
  const modalVue = fs.readFileSync(path.join(srcRoot, 'components', 'AuthModal.vue'), 'utf8')
  const authStoreTs = fs.readFileSync(path.join(srcRoot, 'stores', 'auth.ts'), 'utf8')
  const settingsModalVue = fs.readFileSync(path.join(srcRoot, 'components', 'SettingsModal.vue'), 'utf8')

  // Verify modern-web-guidance sms-otp-form & autofill-sign-up-form attributes
  assert.match(modalVue, /autocomplete="one-time-code"/)
  assert.match(modalVue, /inputmode="numeric"/)
  assert.match(modalVue, /pattern="\\d\{6\}"/)
  assert.match(modalVue, /maxlength="6"/)
  assert.match(modalVue, /type="tel"/)
  assert.match(modalVue, /autocomplete="tel"/)
  assert.match(modalVue, /'current-password'\s*:\s*'new-password'/)

  // Verify password login input uses type="text" (not type="email") so mobile phone numbers can log in with password
  assert.match(modalVue, /id="wf-login-account"[\s\S]*?type="text"[\s\S]*?autocomplete="username"/)

  // Verify store exposes SMS code send, SMS login, and password reset RPC actions
  assert.match(authStoreTs, /rpc\.call<[\s\S]*?>\('auth\.loginSms'/)
  assert.match(authStoreTs, /rpc\.call\('auth\.sendSmsCode'/)
  assert.match(authStoreTs, /rpc\.call\('auth\.sendEmailCode'/)
  assert.match(authStoreTs, /rpc\.call\('auth\.resetPassword'/)

  // Verify SettingsModal hides synthetic @phone.workfunny.local email and displays phone cleanly
  assert.match(settingsModalVue, /authStore\.user\?\.phone/)
  assert.match(settingsModalVue, /@phone\.workfunny\.local/)
})
