import { createApp } from 'vue'
import { createPinia } from 'pinia'
import App from './App.vue'
import { rpc } from './bridge/rpc'
import './styles/main.css'

const errorTimestamps: number[] = []
const MAX_CLIENT_LOGS_PER_WINDOW = 10
const CLIENT_LOG_WINDOW_MS = 10_000

function reportClientError(category: string, message: string, detail?: string, stack?: string): void {
  if (!rpc.isWebView) return
  const now = Date.now()
  while (errorTimestamps.length > 0 && now - errorTimestamps[0] > CLIENT_LOG_WINDOW_MS) {
    errorTimestamps.shift()
  }
  if (errorTimestamps.length >= MAX_CLIENT_LOGS_PER_WINDOW) {
    return
  }
  errorTimestamps.push(now)

  void rpc
    .call(
      'app.logClient',
      {
        level: 'ERROR',
        category,
        message: message.slice(0, 1500),
        detail: detail?.slice(0, 2000),
        stack: stack?.slice(0, 3000),
      },
      5_000,
    )
    .catch(() => {})
}

const app = createApp(App)

app.config.errorHandler = (err, _instance, info) => {
  const msg = err instanceof Error ? err.message : String(err)
  const stack = err instanceof Error ? err.stack : undefined
  reportClientError('vue', msg, info ? `hook=${info}` : undefined, stack)
}

if (typeof window !== 'undefined') {
  window.addEventListener('error', (event) => {
    const err = event.error
    const msg = event.message || (err instanceof Error ? err.message : 'Uncaught window error')
    const detail = event.filename ? `${event.filename}:${event.lineno}:${event.colno}` : undefined
    const stack = err instanceof Error ? err.stack : undefined
    reportClientError('window', msg, detail, stack)
  })

  window.addEventListener('unhandledrejection', (event) => {
    const reason = event.reason
    const msg = reason instanceof Error ? reason.message : String(reason ?? 'Unhandled promise rejection')
    const stack = reason instanceof Error ? reason.stack : undefined
    reportClientError('promise', msg, undefined, stack)
  })
}

app.use(createPinia())
app.mount('#app')
