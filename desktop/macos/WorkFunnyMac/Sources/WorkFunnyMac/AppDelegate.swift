import AppKit
import Darwin
import Foundation
import WebKit

final class AppDelegate: NSObject, NSApplicationDelegate, WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate, NSWindowDelegate {
    private var mainWindow: NSWindow?
    private var webView: WKWebView?
    private var statusItem: NSStatusItem?
    private let daemon = EngineDaemonClient()
    private var isWebViewLoaded = false
    private var pendingMessagesToWebView: [String] = []
    private var forceQuit = false
    /// Held until process exit. O_CLOEXEC keeps the Daemon from inheriting this fd.
    private var instanceLockFD: Int32 = -1

    func applicationDidFinishLaunching(_ notification: Notification) {
        acquireSingleInstanceLock()
        MacHostLogger.shared.log("INFO", "WorkFunnyMac launching")
        setupMainMenu()
        setupStatusBarItem()
        setupMainWindow()
        startDaemon()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showMainWindow()
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        MacHostLogger.shared.log("INFO", "WorkFunnyMac terminating")
        daemon.stop()
    }

    /// Exclusive non-blocking lock acquired before any window or daemon work.
    /// The fd is kept until process exit and is never closed; O_CLOEXEC stops the Daemon from inheriting it.
    private func acquireSingleInstanceLock() {
        let support = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/WorkFunny", isDirectory: true)
        do {
            try FileManager.default.createDirectory(at: support, withIntermediateDirectories: true)
        } catch {
            MacHostLogger.shared.log("ERROR", "instance lock directory failed: \(error.localizedDescription)")
            exit(1)
        }

        let lockPath = support.appendingPathComponent("workfunny.lock").path
        let fd: Int32 = lockPath.withCString { path in
            Darwin.open(path, O_CREAT | O_RDWR | O_CLOEXEC, mode_t(0o600))
        }
        if fd < 0 {
            let err = errno
            MacHostLogger.shared.log("ERROR", "instance lock open failed errno=\(err)")
            exit(1)
        }

        if Darwin.flock(fd, LOCK_EX | LOCK_NB) != 0 {
            let err = errno
            if err == EWOULDBLOCK || err == EAGAIN {
                MacHostLogger.shared.log("INFO", "another instance holds the lock; activating it")
                activateExistingInstance()
                exit(0)
            }
            MacHostLogger.shared.log("ERROR", "instance lock flock failed errno=\(err)")
            exit(1)
        }

        instanceLockFD = fd
    }

    private func activateExistingInstance() {
        let bundleId = Bundle.main.bundleIdentifier ?? "cn.gs.funny.workfunny.desktop"
        let currentPid = ProcessInfo.processInfo.processIdentifier
        for app in NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
        where app.processIdentifier != currentPid {
            app.activate(options: [.activateAllWindows, .activateIgnoringOtherApps])
            break
        }
    }

    // MARK: - Window & WebView Setup

    private func setupMainWindow() {
        let contentRect = NSRect(x: 0, y: 0, width: 1360, height: 860)
        let style: NSWindow.StyleMask = [.titled, .closable, .miniaturizable, .resizable]
        let window = NSWindow(contentRect: contentRect, styleMask: style, backing: .buffered, defer: false)
        window.title = "WorkFunny"
        window.minSize = NSSize(width: 980, height: 640)
        window.center()
        window.delegate = self
        window.isReleasedWhenClosed = false

        let config = WKWebViewConfiguration()
        config.preferences.setValue(true, forKey: "developerExtrasEnabled")
        let userContentController = WKUserContentController()
        userContentController.add(self, name: "workfunny")
        config.userContentController = userContentController

        if let wwwrootURL = resolveWwwrootURL() {
            let schemeHandler = AppSchemeHandler(wwwrootURL: wwwrootURL)
            config.setURLSchemeHandler(schemeHandler, forURLScheme: AppSchemeHandler.scheme)
            MacHostLogger.shared.log("INFO", "Mounted wwwroot at \(wwwrootURL.path)")
        } else {
            MacHostLogger.shared.log("ERROR", "Bundled wwwroot directory not found")
        }

        let wv = WKWebView(frame: contentRect, configuration: config)
        wv.navigationDelegate = self
        wv.uiDelegate = self
        wv.autoresizingMask = [.width, .height]
        window.contentView = wv

        self.mainWindow = window
        self.webView = wv

        if let startURL = URL(string: "\(AppSchemeHandler.scheme)://\(AppSchemeHandler.host)/index.html") {
            wv.load(URLRequest(url: startURL))
        }

        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func startDaemon() {
        daemon.onReady = { version, logsDir in
            MacHostLogger.shared.log("INFO", "Engine daemon ready version=\(version) logsDir=\(logsDir)")
        }

        daemon.onRpcResponse = { [weak self] _, payloadJSON in
            self?.deliverMessageToWebView(payloadJSON)
        }

        daemon.onEngineEvent = { [weak self] payloadJSON in
            self?.deliverMessageToWebView(payloadJSON)
        }

        daemon.onHostRequest = { [weak self] id, action, params in
            self?.handleHostRequest(id: id, action: action, params: params)
        }

        daemon.onHostNotify = { [weak self] action, params in
            self?.handleHostNotify(action: action, params: params)
        }

        daemon.onDaemonTerminated = { [weak self] status in
            guard let self else { return }
            let alert = NSAlert()
            alert.alertStyle = .critical
            alert.messageText = "WorkFunny 引擎意外退出"
            alert.informativeText = "后台引擎进程已退出（退出码：\(status)）。\n日志目录：\(MacHostLogger.shared.logsDirectory.path)"
            alert.addButton(withTitle: "打开日志目录")
            alert.addButton(withTitle: "关闭")
            if alert.runModal() == .alertFirstButtonReturn {
                NSWorkspace.shared.open(MacHostLogger.shared.logsDirectory)
            }
            _ = self
        }

        guard let daemonURL = resolveDaemonExecutableURL() else {
            let alert = NSAlert()
            alert.alertStyle = .critical
            alert.messageText = "缺少 WorkFunny 引擎组件"
            alert.informativeText = "未在应用包内找到 WorkFunny.Engine.Daemon，请重新下载完整安装包。"
            alert.runModal()
            return
        }

        do {
            try daemon.start(daemonExecutableURL: daemonURL)
        } catch {
            MacHostLogger.shared.log("ERROR", "Failed to start daemon: \(error.localizedDescription)")
            let alert = NSAlert()
            alert.alertStyle = .critical
            alert.messageText = "无法启动 WorkFunny 引擎"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    // MARK: - WKScriptMessageHandler (WebView -> Daemon)

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.name == "workfunny" else { return }

        if let str = message.body as? String,
           let data = str.data(using: .utf8),
           let obj = try? JSONSerialization.jsonObject(with: data, options: []) {
            daemon.sendRpcFromWebView(connectionId: "main", trustLevel: "main", payloadObject: obj)
        } else if JSONSerialization.isValidJSONObject(message.body) {
            daemon.sendRpcFromWebView(connectionId: "main", trustLevel: "main", payloadObject: message.body)
        }
    }

    // MARK: - Daemon -> WebView

    private func deliverMessageToWebView(_ jsonString: String) {
        guard isWebViewLoaded, let webView else {
            pendingMessagesToWebView.append(jsonString)
            return
        }

        // Safely pass the JSON string literal into window.__workfunnyReceiveHostMessage(...)
        guard let encoded = try? JSONSerialization.data(withJSONObject: [jsonString], options: []),
              let arrayLiteral = String(data: encoded, encoding: .utf8),
              arrayLiteral.count >= 2 else {
            return
        }
        let jsStringLiteral = String(arrayLiteral.dropFirst().dropLast())
        let script = "window.__workfunnyReceiveHostMessage && window.__workfunnyReceiveHostMessage(\(jsStringLiteral));"
        webView.evaluateJavaScript(script, completionHandler: nil)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        isWebViewLoaded = true
        let queued = pendingMessagesToWebView
        pendingMessagesToWebView.removeAll()
        for msg in queued {
            deliverMessageToWebView(msg)
        }
    }

    // MARK: - Host Native Capabilities

    private func handleHostRequest(id: String, action: String, params: [String: Any]) {
        switch action {
        case "selectWorkspace":
            let panel = NSOpenPanel()
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.allowsMultipleSelection = false
            panel.canCreateDirectories = true
            panel.prompt = "选择工作区"
            if let initial = params["initialPath"] as? String, !initial.isEmpty {
                panel.directoryURL = URL(fileURLWithPath: initial)
            }

            if let window = mainWindow {
                panel.beginSheetModal(for: window) { [weak self] response in
                    if response == .OK, let url = panel.url {
                        self?.daemon.sendHostResponse(id: id, ok: true, data: ["path": url.path])
                    } else {
                        self?.daemon.sendHostResponse(id: id, ok: true, data: [:])
                    }
                }
            } else {
                let response = panel.runModal()
                if response == .OK, let url = panel.url {
                    daemon.sendHostResponse(id: id, ok: true, data: ["path": url.path])
                } else {
                    daemon.sendHostResponse(id: id, ok: true, data: [:])
                }
            }

        case "confirmElevation":
            let method = params["method"] as? String ?? "privileged action"
            let description = params["description"] as? String ?? "此操作将修改受保护的配置或权限边界。"
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "安全提权确认"
            alert.informativeText = "操作：\(method)\n\n\(description)\n\n请确认这是你主动发起的操作。"
            alert.addButton(withTitle: "允许")
            alert.addButton(withTitle: "拒绝")
            let confirmed = alert.runModal() == .alertFirstButtonReturn
            daemon.sendHostResponse(id: id, ok: true, data: ["confirmed": confirmed])

        default:
            daemon.sendHostResponse(id: id, ok: false, error: "Unsupported host request: \(action)")
        }
    }

    private func handleHostNotify(action: String, params: [String: Any]) {
        switch action {
        case "openExternal":
            if let raw = params["url"] as? String, let url = URL(string: raw),
               let scheme = url.scheme?.lowercased(), (scheme == "http" || scheme == "https") {
                NSWorkspace.shared.open(url)
            }

        case "revealInFinder":
            if let path = params["path"] as? String, !path.isEmpty {
                let url = URL(fileURLWithPath: path)
                var isDir: ObjCBool = false
                if FileManager.default.fileExists(atPath: path, isDirectory: &isDir) {
                    if isDir.boolValue {
                        NSWorkspace.shared.open(url)
                    } else {
                        NSWorkspace.shared.activateFileViewerSelecting([url])
                    }
                }
            }

        case "windowControl":
            let cmd = params["action"] as? String ?? ""
            switch cmd {
            case "minimize": mainWindow?.miniaturize(nil)
            case "maximize", "toggleMaximize": mainWindow?.zoom(nil)
            case "close": mainWindow?.performClose(nil)
            default: break
            }

        case "themeChanged":
            if let theme = params["theme"] as? String {
                applyWindowAppearance(theme: theme)
            }

        default:
            break
        }
    }

    private func applyWindowAppearance(theme: String) {
        if theme == "obsidian-jade" {
            mainWindow?.appearance = NSAppearance(named: .darkAqua)
        } else {
            mainWindow?.appearance = NSAppearance(named: .aqua)
        }
    }

    // MARK: - Window Close & Status Bar

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if forceQuit {
            return true
        }
        sender.orderOut(nil)
        return false
    }

    private func setupStatusBarItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        item.button?.title = "WF"
        let menu = NSMenu()
        menu.addItem(NSMenuItem(title: "显示 WorkFunny", action: #selector(showMainWindow), keyEquivalent: ""))
        menu.addItem(NSMenuItem(title: "打开日志目录", action: #selector(openLogsDirectory), keyEquivalent: ""))
        menu.addItem(NSMenuItem.separator())
        menu.addItem(NSMenuItem(title: "退出 WorkFunny", action: #selector(quitApplication), keyEquivalent: "q"))
        item.menu = menu
        self.statusItem = item
    }

    /// Standard macOS menu bar including Edit menu so Cmd+C/V/X/A/Z work inside WKWebView & Monaco.
    private func setupMainMenu() {
        let mainMenu = NSMenu()

        let appMenuItem = NSMenuItem()
        mainMenu.addItem(appMenuItem)
        let appMenu = NSMenu()
        appMenu.addItem(NSMenuItem(title: "关于 WorkFunny", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: ""))
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(NSMenuItem(title: "隐藏 WorkFunny", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h"))
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(NSMenuItem(title: "退出 WorkFunny", action: #selector(quitApplication), keyEquivalent: "q"))
        appMenuItem.submenu = appMenu

        let editMenuItem = NSMenuItem()
        mainMenu.addItem(editMenuItem)
        let editMenu = NSMenu(title: "编辑")
        editMenu.addItem(NSMenuItem(title: "撤销", action: Selector(("undo:")), keyEquivalent: "z"))
        editMenu.addItem(NSMenuItem(title: "重做", action: Selector(("redo:")), keyEquivalent: "Z"))
        editMenu.addItem(NSMenuItem.separator())
        editMenu.addItem(NSMenuItem(title: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x"))
        editMenu.addItem(NSMenuItem(title: "拷贝", action: #selector(NSText.copy(_:)), keyEquivalent: "c"))
        editMenu.addItem(NSMenuItem(title: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v"))
        editMenu.addItem(NSMenuItem(title: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a"))
        editMenuItem.submenu = editMenu

        let windowMenuItem = NSMenuItem()
        mainMenu.addItem(windowMenuItem)
        let windowMenu = NSMenu(title: "窗口")
        windowMenu.addItem(NSMenuItem(title: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m"))
        windowMenu.addItem(NSMenuItem(title: "关闭窗口", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w"))
        windowMenuItem.submenu = windowMenu

        NSApp.mainMenu = mainMenu
    }

    @objc private func showMainWindow() {
        mainWindow?.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    @objc private func openLogsDirectory() {
        NSWorkspace.shared.open(MacHostLogger.shared.logsDirectory)
    }

    @objc private func quitApplication() {
        forceQuit = true
        NSApp.terminate(nil)
    }

    // MARK: - Bundle Resource Resolution

    private func resolveWwwrootURL() -> URL? {
        if let res = Bundle.main.resourceURL {
            let bundled = res.appendingPathComponent("wwwroot", isDirectory: true)
            if FileManager.default.fileExists(atPath: bundled.path) {
                return bundled
            }
        }
        // Development fallback relative to executable
        let exeDir = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()
        let devFallback = exeDir.appendingPathComponent("wwwroot", isDirectory: true)
        return FileManager.default.fileExists(atPath: devFallback.path) ? devFallback : nil
    }

    private func resolveDaemonExecutableURL() -> URL? {
        if let res = Bundle.main.resourceURL {
            let bundled = res.appendingPathComponent("daemon/WorkFunny.Engine.Daemon")
            if FileManager.default.isExecutableFile(atPath: bundled.path) {
                return bundled
            }
        }
        let exeDir = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()
        let devFallback = exeDir.appendingPathComponent("daemon/WorkFunny.Engine.Daemon")
        return FileManager.default.isExecutableFile(atPath: devFallback.path) ? devFallback : nil
    }
}
