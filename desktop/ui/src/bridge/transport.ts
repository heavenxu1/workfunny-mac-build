export type HostTransportKind = 'webview2' | 'wkwebview' | 'custom' | 'dev-fallback'

export interface HostTransport {
  readonly kind: HostTransportKind
  readonly isNativeHost: boolean
  readonly supportsAdditionalObjects: boolean
  readonly supportsSharedBuffer: boolean
  postMessage(message: unknown): void
  postMessageWithAdditionalObjects?(message: unknown, additionalObjects: unknown[]): void
  subscribe(onMessage: (raw: unknown) => void): () => void
}

export interface WebView2SharedBufferEvent extends Event {
  getBuffer?: () => ArrayBuffer
  additionalData?: unknown
}

export interface WebView2BridgeExt {
  postMessage?: (message: unknown) => void
  postMessageWithAdditionalObjects?: (message: unknown, additionalObjects: unknown[]) => void
  releaseBuffer?: (buffer: ArrayBuffer) => void
  addEventListener?: (type: string, listener: EventListenerOrEventListenerObject) => void
  removeEventListener?: (type: string, listener: EventListenerOrEventListenerObject) => void
}

export interface WKWebViewMessageHandler {
  postMessage?: (message: unknown) => void
}

interface GlobalWindowWithHosts {
  chrome?: {
    webview?: WebView2BridgeExt
  }
  webkit?: {
    messageHandlers?: Record<string, WKWebViewMessageHandler | undefined>
  }
  __workfunnyReceiveHostMessage?: (raw: unknown) => void
  addEventListener?: (type: string, listener: EventListenerOrEventListenerObject) => void
  removeEventListener?: (type: string, listener: EventListenerOrEventListenerObject) => void
}

function getGlobalWindow(): GlobalWindowWithHosts | undefined {
  if (typeof window === 'undefined') return undefined
  return window as unknown as GlobalWindowWithHosts
}

export function parseRawTransportPayload(raw: unknown): unknown {
  if (typeof raw === 'string') {
    try {
      return JSON.parse(raw)
    } catch {
      return undefined
    }
  }
  return raw
}

export class WebView2Transport implements HostTransport {
  public readonly kind: HostTransportKind = 'webview2'
  public readonly isNativeHost = true
  private readonly webview: WebView2BridgeExt

  public constructor(webview: WebView2BridgeExt) {
    this.webview = webview
  }

  public get supportsAdditionalObjects(): boolean {
    return typeof this.webview.postMessageWithAdditionalObjects === 'function'
  }

  public get supportsSharedBuffer(): boolean {
    return typeof this.webview.addEventListener === 'function'
  }

  public postMessage(message: unknown): void {
    this.webview.postMessage?.(message)
  }

  public postMessageWithAdditionalObjects(message: unknown, additionalObjects: unknown[]): void {
    if (typeof this.webview.postMessageWithAdditionalObjects === 'function') {
      this.webview.postMessageWithAdditionalObjects(message, additionalObjects)
      return
    }
    this.postMessage(message)
  }

  public subscribe(onMessage: (raw: unknown) => void): () => void {
    if (!this.webview.addEventListener) {
      return () => {}
    }

    const handleMessage = (event: Event): void => {
      const msgEvent = event as MessageEvent
      const parsed = parseRawTransportPayload(msgEvent.data)
      if (parsed !== undefined) {
        onMessage(parsed)
      }
    }

    const handleSharedBuffer = (event: Event): void => {
      const sbEvent = event as WebView2SharedBufferEvent
      const buffer = sbEvent.getBuffer?.()
      if (!buffer) return

      try {
        let metaObj: { sharedBuffer?: boolean; byteLength?: number } | null = null
        if (typeof sbEvent.additionalData === 'string') {
          try {
            metaObj = JSON.parse(sbEvent.additionalData) as { sharedBuffer?: boolean; byteLength?: number }
          } catch {
            metaObj = null
          }
        } else if (sbEvent.additionalData && typeof sbEvent.additionalData === 'object') {
          metaObj = sbEvent.additionalData as { sharedBuffer?: boolean; byteLength?: number }
        }

        const byteLength =
          metaObj &&
          typeof metaObj.byteLength === 'number' &&
          metaObj.byteLength >= 0 &&
          metaObj.byteLength <= buffer.byteLength
            ? metaObj.byteLength
            : buffer.byteLength

        const json = new TextDecoder('utf-8').decode(new Uint8Array(buffer, 0, byteLength))
        const parsed = JSON.parse(json) as unknown
        onMessage(parsed)
      } catch {
        // Ignore malformed shared buffer payload
      } finally {
        try {
          this.webview.releaseBuffer?.(buffer)
        } catch {
          // Ignore releaseBuffer errors during teardown
        }
      }
    }

    this.webview.addEventListener('message', handleMessage as EventListener)
    this.webview.addEventListener('sharedbufferreceived', handleSharedBuffer as EventListener)

    return () => {
      this.webview.removeEventListener?.('message', handleMessage as EventListener)
      this.webview.removeEventListener?.('sharedbufferreceived', handleSharedBuffer as EventListener)
    }
  }
}

export class WKWebViewTransport implements HostTransport {
  public readonly kind: HostTransportKind = 'wkwebview'
  public readonly isNativeHost = true
  public readonly supportsAdditionalObjects = false
  public readonly supportsSharedBuffer = false
  private readonly handler: WKWebViewMessageHandler

  public constructor(handler: WKWebViewMessageHandler) {
    this.handler = handler
  }

  public postMessage(message: unknown): void {
    this.handler.postMessage?.(message)
  }

  public subscribe(onMessage: (raw: unknown) => void): () => void {
    const win = getGlobalWindow()
    if (!win) return () => {}

    const prevReceiver = win.__workfunnyReceiveHostMessage
    const receiver = (raw: unknown): void => {
      const parsed = parseRawTransportPayload(raw)
      if (parsed !== undefined) {
        onMessage(parsed)
      }
    }
    win.__workfunnyReceiveHostMessage = receiver

    const customEventHandler = (event: Event): void => {
      const detail = (event as CustomEvent<unknown>).detail
      receiver(detail)
    }
    win.addEventListener?.('workfunny:host-message', customEventHandler as EventListener)

    return () => {
      if (win.__workfunnyReceiveHostMessage === receiver) {
        if (prevReceiver) {
          win.__workfunnyReceiveHostMessage = prevReceiver
        } else {
          delete win.__workfunnyReceiveHostMessage
        }
      }
      win.removeEventListener?.('workfunny:host-message', customEventHandler as EventListener)
    }
  }
}

export class DevFallbackTransport implements HostTransport {
  public readonly kind: HostTransportKind = 'dev-fallback'
  public readonly isNativeHost = false
  public readonly supportsAdditionalObjects = false
  public readonly supportsSharedBuffer = false

  public postMessage(_message: unknown): void {
    // No-op in browser dev fallback mode
  }

  public subscribe(_onMessage: (raw: unknown) => void): () => void {
    return () => {}
  }
}

export function detectHostTransport(): HostTransport {
  const win = getGlobalWindow()
  if (win?.chrome?.webview?.postMessage) {
    return new WebView2Transport(win.chrome.webview)
  }
  const wkHandler = win?.webkit?.messageHandlers?.workfunny
  if (wkHandler?.postMessage) {
    return new WKWebViewTransport(wkHandler)
  }
  return new DevFallbackTransport()
}
