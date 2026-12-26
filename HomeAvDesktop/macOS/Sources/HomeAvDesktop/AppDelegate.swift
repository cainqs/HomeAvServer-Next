import AppKit
import Carbon.HIToolbox
import WebKit

private let homeAvSpotlightHotKeySignature: OSType = 0x48415653
private let homeAvSpotlightHotKeyId: UInt32 = 1

private func homeAvSpotlightHotKeyHandler(
    _ nextHandler: EventHandlerCallRef?,
    _ event: EventRef?,
    _ userData: UnsafeMutableRawPointer?
) -> OSStatus {
    guard let event, let userData else { return OSStatus(eventNotHandledErr) }
    var hotKeyID = EventHotKeyID()
    let status = GetEventParameter(
        event,
        EventParamName(kEventParamDirectObject),
        EventParamType(typeEventHotKeyID),
        nil,
        MemoryLayout<EventHotKeyID>.size,
        nil,
        &hotKeyID
    )
    guard status == noErr,
          hotKeyID.signature == homeAvSpotlightHotKeySignature,
          hotKeyID.id == homeAvSpotlightHotKeyId else {
        return OSStatus(eventNotHandledErr)
    }
    let delegate = Unmanaged<AppDelegate>.fromOpaque(userData).takeUnretainedValue()
    DispatchQueue.main.async {
        delegate.openSpotlightFromHotKey()
    }
    return noErr
}

private final class SpotlightPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

private final class WeakWebView {
    weak var value: WKWebView?
    init(_ value: WKWebView) { self.value = value }
}

final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate, WKScriptMessageHandler, WKUIDelegate, WKNavigationDelegate, WKDownloadDelegate {
    private let store = DesktopConfigStore()
    private var service: ServiceManager!
    private var window: NSWindow!
    private var webView: WKWebView!
    private var statusItem: NSStatusItem!
    private var bridgeScriptSource: String = ""
    private var lastServiceError: String = ""
    private var didInitialLoad = false
    private var childWindows: [NSWindow] = []
    private var detailWindow: NSWindow?
    private var detailWebView: WKWebView?
    private var spotlightHotKeyRef: EventHotKeyRef?
    private var spotlightEventHandlerRef: EventHandlerRef?
    private var spotlightLocalMonitor: Any?
    private var spotlightGlobalHotKeyRegistered = false
    private var pendingSpotlightOpen = false
    private var spotlightPanel: SpotlightPanel?
    private var spotlightWebView: WKWebView?
    private var previousSpotlightApplication: NSRunningApplication?
    private var restoreMainWindowAfterSpotlight = false
    private let replyTargetsLock = NSLock()
    private var replyTargets: [Int: WeakWebView] = [:]
    private var spotlightEscapeMonitor: Any?

    func applicationDidFinishLaunching(_ notification: Notification) {
        service = ServiceManager(store: store)
        bridgeScriptSource = loadBridgeScript() ?? ""
        setupMenu()
        setupWindow()
        setupStatusItem()
        setupSpotlightHotKey()
        showLoadingPage("正在启动并连接 HomeAvServer…")

        let cfg = store.read()
        if !cfg.desktop.startMinimized {
            showWindow()
        }

        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            let cfg = self.store.read()
            let portal = self.store.normalizedPortalUrl(cfg)
            var err = ""
            if cfg.launcher.mode == "server" && cfg.desktop.autoStartServer {
                if let issue = self.service.start() {
                    err = issue
                }
            }
            if cfg.launcher.mode == "client" && cfg.desktop.autoStartServer {
                if let issue = self.service.start() {
                    err = issue
                } else {
                    let local = self.service.ensureLocalService(timeout: 25)
                    if !local.ok { err = local.error ?? "本机文件服务未就绪" }
                }
            }
            if cfg.launcher.mode == "server" && !portal.isEmpty {
                if !self.waitForPortal(portal, timeout: err.isEmpty ? 60 : 5) {
                    err = err.isEmpty ? "等待本机门户 \(portal) 就绪超时（请查看日志）" : err
                }
            }
            self.lastServiceError = err
            DispatchQueue.main.async {
                self.didInitialLoad = true
                self.loadTargetURL()
            }
        }
    }

    // MARK: - Config / bridge script

    private func loadBridgeScript() -> String? {
        var candidates: [String] = []
        if let r = Bundle.main.resourceURL { candidates.append(r.appendingPathComponent("native-bridge.js").path) }
        candidates.append(Bundle.main.bundleURL.appendingPathComponent("Contents/Resources/native-bridge.js").path)
        if let env = ProcessInfo.processInfo.environment["HOMEAV_NATIVE_BRIDGE"], !env.isEmpty { candidates.append(env) }
        let cwd = FileManager.default.currentDirectoryPath
        candidates.append("\(cwd)/../native-bridge.js")
        candidates.append("\(cwd)/HomeAvDesktop/native-bridge.js")
        candidates.append("\(cwd)/native-bridge.js")
        candidates.append(Bundle.main.bundleURL.deletingLastPathComponent().appendingPathComponent("native-bridge.js").path)
        let exeDir = Bundle.main.executableURL?.deletingLastPathComponent().path ?? ""
        if !exeDir.isEmpty {
            candidates.append("\(exeDir)/../Resources/native-bridge.js")
            candidates.append("\(exeDir)/native-bridge.js")
        }
        for path in candidates where !path.isEmpty {
            if let s = try? String(contentsOfFile: path, encoding: .utf8), !s.isEmpty { return s }
        }
        return nil
    }

    private func normalizedPortalUrl(_ cfg: FullDesktopConfig) -> String {
        store.normalizedPortalUrl(cfg)
    }

    private func makePayload(_ cfg: FullDesktopConfig, reachable: Bool, extraError: String? = nil) -> [String: Any] {
        let portal = store.normalizedPortalUrl(cfg)
        let launcher = service.resolveLauncher()?.display ?? ""
        var effectiveReachable = reachable
        if cfg.launcher.mode == "client" {
            if let rt = service.readClientRuntime() {
                effectiveReachable = ServiceManager.localServiceHealth(rt.url, token: rt.token, timeout: 0.8)
            } else {
                effectiveReachable = false
            }
        }
        var d: [String: Any] = [
            "platform": "macos",
            "dataDir": store.dataDir.path,
            "mode": cfg.launcher.mode,
            "serverUrl": cfg.launcher.serverUrl,
            "portalPort": cfg.launcher.portalPort,
            "closeBehavior": cfg.desktop.closeBehavior,
            "startMinimized": cfg.desktop.startMinimized,
            "autoStartServer": cfg.desktop.autoStartServer,
            "stopServiceOnExit": cfg.desktop.stopServiceOnExit,
            "portalUrl": portal,
            "launcherPath": launcher,
            "serviceRunning": service.isRunning,
            "ownedService": service.isRunning,
            "serviceReachable": effectiveReachable,
            "lastError": extraError ?? lastServiceError
        ]
        if let pid = service.pid { d["pid"] = Int(pid) } else { d["pid"] = NSNull() }
        return d
    }

    // MARK: - Window / WebView

    private func setupWindow() {
        let config = WKWebViewConfiguration()
        config.defaultWebpagePreferences.allowsContentJavaScript = true
        let ucc = config.userContentController
        ucc.add(self, name: "homeav")
        if !bridgeScriptSource.isEmpty {
            let script = WKUserScript(source: bridgeScriptSource, injectionTime: .atDocumentStart, forMainFrameOnly: false)
            ucc.addUserScript(script)
        }
        webView = WKWebView(frame: .zero, configuration: config)
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.allowsBackForwardNavigationGestures = false
        webView.translatesAutoresizingMaskIntoConstraints = false

        let firstFrame: NSRect
        if let vf = NSScreen.main?.visibleFrame {
            let w = min(max(1440, vf.width * 0.90), max(1200, vf.width - 48))
            let h = min(max(900, vf.height * 0.90), max(760, vf.height - 48))
            firstFrame = NSRect(x: 0, y: 0, width: w, height: h)
        } else {
            firstFrame = NSRect(x: 0, y: 0, width: 1500, height: 940)
        }
        window = NSWindow(
            contentRect: firstFrame,
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "HomeAV"
        window.minSize = NSSize(width: 1100, height: 700)
        window.center()
        window.delegate = self
        window.contentView = NSView()
        window.contentView?.addSubview(webView)
        if let cv = window.contentView {
            NSLayoutConstraint.activate([
                webView.leadingAnchor.constraint(equalTo: cv.leadingAnchor),
                webView.trailingAnchor.constraint(equalTo: cv.trailingAnchor),
                webView.topAnchor.constraint(equalTo: cv.topAnchor),
                webView.bottomAnchor.constraint(equalTo: cv.bottomAnchor)
            ])
        }
    }

    private func showWindow() {
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    // MARK: - Spotlight-style code lookup

    private func setupSpotlightHotKey() {
        var eventType = EventTypeSpec(
            eventClass: OSType(kEventClassKeyboard),
            eventKind: UInt32(kEventHotKeyPressed)
        )
        let installStatus = InstallEventHandler(
            GetApplicationEventTarget(),
            homeAvSpotlightHotKeyHandler,
            1,
            &eventType,
            Unmanaged.passUnretained(self).toOpaque(),
            &spotlightEventHandlerRef
        )
        if installStatus == noErr {
            let hotKeyID = EventHotKeyID(signature: homeAvSpotlightHotKeySignature, id: homeAvSpotlightHotKeyId)
            let registerStatus = RegisterEventHotKey(
                UInt32(kVK_ANSI_Grave),
                UInt32(cmdKey),
                hotKeyID,
                GetApplicationEventTarget(),
                0,
                &spotlightHotKeyRef
            )
            spotlightGlobalHotKeyRegistered = registerStatus == noErr
        }

        // 全局注册失败时（或被系统占用），至少保证 App 激活时 ⌘` 可用。
        if !spotlightGlobalHotKeyRegistered {
            spotlightLocalMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                let mods = event.modifierFlags.intersection([.command, .control, .option, .shift])
                if event.keyCode == UInt16(kVK_ANSI_Grave) && mods == [.command] {
                    self?.openSpotlightFromHotKey()
                    return nil
                }
                return event
            }
        }
    }

    fileprivate func openSpotlightFromHotKey() {
        if let panel = spotlightPanel, panel.isVisible {
            hideSpotlightPanel()
            return
        }
        let panel = ensureSpotlightPanel()
        resizeSpotlightPanel(height: 68)
        positionSpotlightPanel(panel)

        let selfPid = ProcessInfo.processInfo.processIdentifier
        let previous = NSWorkspace.shared.frontmostApplication
        if previous?.processIdentifier != selfPid {
            previousSpotlightApplication = previous
            restoreMainWindowAfterSpotlight = window.isVisible
            if window.isVisible { window.orderOut(nil) }
        } else {
            previousSpotlightApplication = nil
            restoreMainWindowAfterSpotlight = false
        }

        NSApp.activate(ignoringOtherApps: true)
        panel.makeKeyAndOrderFront(nil)
        pendingSpotlightOpen = true
        dispatchSpotlightOpenIfReady()
    }

    private func ensureSpotlightPanel() -> SpotlightPanel {
        if let existing = spotlightPanel { return existing }
        let panel = SpotlightPanel(
            contentRect: NSRect(x: 0, y: 0, width: 840, height: 68),
            styleMask: [.borderless],
            backing: .buffered,
            defer: false
        )
        panel.isFloatingPanel = true
        panel.level = .floating
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
        panel.backgroundColor = NSColor(calibratedRed: 20 / 255, green: 22 / 255, blue: 26 / 255, alpha: 1)
        panel.hasShadow = true
        panel.isOpaque = true
        panel.isReleasedWhenClosed = false

        let config = WKWebViewConfiguration()
        config.defaultWebpagePreferences.allowsContentJavaScript = true
        let ucc = config.userContentController
        ucc.add(self, name: "homeav")
        if !bridgeScriptSource.isEmpty {
            ucc.addUserScript(WKUserScript(source: bridgeScriptSource, injectionTime: .atDocumentStart, forMainFrameOnly: false))
        }
        let wv = WKWebView(frame: .zero, configuration: config)
        wv.navigationDelegate = self
        wv.uiDelegate = self
        wv.autoresizingMask = [.width, .height]
        if #available(macOS 12.0, *) {
            wv.underPageBackgroundColor = NSColor(calibratedRed: 20 / 255, green: 22 / 255, blue: 26 / 255, alpha: 1)
        }
        panel.contentView = wv
        spotlightPanel = panel
        spotlightWebView = wv
        if spotlightEscapeMonitor == nil {
            spotlightEscapeMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, let panel = self.spotlightPanel, panel.isVisible else { return event }
                guard event.keyCode == 53, event.window === panel || NSApp.keyWindow === panel else { return event }
                self.hideSpotlightPanel()
                return nil
            }
        }

        let cfg = store.read()
        let portal = normalizedPortalUrl(cfg).trimmingCharacters(in: .whitespacesAndNewlines).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if !portal.isEmpty, let url = URL(string: portal + "/spotlight") {
            wv.load(URLRequest(url: url))
        }
        return panel
    }

    private func positionSpotlightPanel(_ panel: NSPanel) {
        guard let screen = NSScreen.main ?? NSScreen.screens.first else { return }
        let vf = screen.visibleFrame
        let size = panel.frame.size
        let topInset = min(120, max(64, vf.height * 0.11))
        panel.setFrameOrigin(NSPoint(x: vf.midX - size.width / 2, y: vf.maxY - topInset - size.height))
    }

    private func resizeSpotlightPanel(height: Int) {
        guard let panel = spotlightPanel else { return }
        let screen = panel.screen ?? NSScreen.main ?? NSScreen.screens.first
        let visibleHeight = screen.map { panel.frame.maxY - $0.visibleFrame.minY } ?? 760
        let maxHeight = min(760, max(68, visibleHeight))
        let nextHeight = min(max(CGFloat(height), 68), maxHeight)
        var frame = panel.frame
        frame.origin.y = frame.maxY - nextHeight
        frame.size.height = nextHeight
        panel.setFrame(frame, display: true)
    }

    private func hideSpotlightPanel() {
        spotlightPanel?.orderOut(nil)
        pendingSpotlightOpen = false
        let previous = previousSpotlightApplication
        previousSpotlightApplication = nil
        let restoreMain = restoreMainWindowAfterSpotlight
        restoreMainWindowAfterSpotlight = false
        if let previous, previous.processIdentifier != ProcessInfo.processInfo.processIdentifier {
            previous.activate(options: [.activateIgnoringOtherApps])
            if restoreMain {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) { [weak self] in
                    self?.window.orderBack(nil)
                }
            }
        } else if restoreMain {
            window.orderBack(nil)
        }
    }

    private func dispatchSpotlightOpenIfReady(attempt: Int = 0) {
        guard pendingSpotlightOpen, let target = spotlightWebView else { return }
        let js = "window.__homeavOpenSpotlight ? (window.__homeavOpenSpotlight(), true) : false"
        target.evaluateJavaScript(js) { [weak self] result, _ in
            guard let self else { return }
            if (result as? Bool) == true {
                self.pendingSpotlightOpen = false
            } else if attempt < 30 {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) {
                    self.dispatchSpotlightOpenIfReady(attempt: attempt + 1)
                }
            }
        }
    }

    private func hideToTray() {
        window.orderOut(nil)
        NSApp.setActivationPolicy(.accessory)
    }

    func applicationWillTerminate(_ notification: Notification) {
        if let ref = spotlightHotKeyRef {
            UnregisterEventHotKey(ref)
        }
        if let handler = spotlightEventHandlerRef {
            RemoveEventHandler(handler)
        }
        if let monitor = spotlightLocalMonitor {
            NSEvent.removeMonitor(monitor)
        }
        if let monitor = spotlightEscapeMonitor {
            NSEvent.removeMonitor(monitor)
        }
    }

    private func setupStatusItem() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = statusItem.button {
            if let img = NSImage(named: "MenuBarIcon") {
                img.isTemplate = true
                button.image = img
            } else if let img = NSImage(systemSymbolName: "play.rectangle.fill", accessibilityDescription: "HomeAV") {
                img.isTemplate = true
                button.image = img
            } else {
                button.title = "HAV"
            }
        }
        let menu = NSMenu()
        let items: [(String, Selector, String)] = [
            ("显示主窗口", #selector(trayShowWindow), ""),
            ("浏览（AvPlayer）", #selector(trayOpenBrowse), ""),
            ("抓取任务", #selector(trayOpenCrawler), ""),
            ("打开网页版", #selector(trayOpenPortal), ""),
            ("启动 / 重连服务", #selector(trayReconnect), ""),
            ("重新加载页面", #selector(trayReload), ""),
            ("打开日志目录", #selector(trayOpenLogs), ""),
            ("退出", #selector(trayQuit), "")
        ]
        for (title, action, key) in items {
            if title == "退出" {
                menu.addItem(makeMonitorMenuItem())
                menu.addItem(NSMenuItem.separator())
            }
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.target = self
            menu.addItem(item)
        }
        statusItem.menu = menu
    }

    private func makeMonitorMenuItem() -> NSMenuItem {
        let root = NSMenuItem(title: "切换显示器", action: nil, keyEquivalent: "")
        let submenu = NSMenu(title: "切换显示器")
        let sources: [(String, String)] = [
            ("HDMI1", "hdmi1"),
            ("HDMI2", "hdmi2"),
            ("DP", "dp"),
            ("Type-C", "typec")
        ]
        for (title, key) in sources {
            let item = NSMenuItem(title: title, action: #selector(traySwitchMonitor(_:)), keyEquivalent: "")
            item.target = self
            item.representedObject = key
            submenu.addItem(item)
        }
        root.submenu = submenu
        return root
    }

    @objc private func traySwitchMonitor(_ sender: NSMenuItem) {
        guard let source = sender.representedObject as? String else { return }
        switchMonitor(source: source)
    }

    private func switchMonitor(source: String) {
        let cfg = store.read()
        let portal = normalizedPortalUrl(cfg)
        guard !portal.isEmpty,
              let base = URL(string: portal),
              let url = URL(string: "api/monitor/input", relativeTo: base) else {
            showMonitorError("未配置服务器地址")
            return
        }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.timeoutInterval = 15
        req.httpBody = try? JSONSerialization.data(withJSONObject: ["source": source])
        URLSession.shared.dataTask(with: req) { [weak self] data, resp, err in
            var failure: String?
            if let err = err {
                failure = err.localizedDescription
            } else if let http = resp as? HTTPURLResponse, !(200...299).contains(http.statusCode) {
                if let data = data,
                   let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                   let msg = obj["error"] as? String {
                    failure = msg
                } else {
                    failure = "HTTP \(http.statusCode)"
                }
            } else if let data = data,
                      let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                      (obj["ok"] as? Bool) == false {
                failure = (obj["error"] as? String) ?? "切换失败"
            }
            if let failure = failure {
                DispatchQueue.main.async { self?.showMonitorError(failure) }
            }
        }.resume()
    }

    private func showMonitorError(_ message: String) {
        let alert = NSAlert()
        alert.messageText = "切换显示器失败"
        alert.informativeText = message
        alert.alertStyle = .warning
        alert.runModal()
    }

    private func setupMenu() {
        let mainMenu = NSMenu()

        let appItem = NSMenuItem()
        mainMenu.addItem(appItem)
        let appMenu = NSMenu(title: "HomeAV")
        appMenu.addItem(withTitle: "关于 HomeAV", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(withTitle: "隐藏 HomeAV", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        let quitItem = NSMenuItem(title: "退出 HomeAV", action: #selector(trayQuit), keyEquivalent: "q")
        quitItem.target = self
        appMenu.addItem(quitItem)
        appItem.submenu = appMenu

        let editItem = NSMenuItem()
        mainMenu.addItem(editItem)
        let editMenu = NSMenu(title: "编辑")
        let undo = NSMenuItem(title: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(undo)
        let redo = NSMenuItem(title: "重做", action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(redo)
        editMenu.addItem(NSMenuItem.separator())
        editMenu.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = editMenu

        let viewItem = NSMenuItem()
        mainMenu.addItem(viewItem)
        let viewMenu = NSMenu(title: "显示")
        let reloadItem = NSMenuItem(title: "重新加载", action: #selector(trayReload), keyEquivalent: "r")
        reloadItem.target = self
        viewMenu.addItem(reloadItem)
        viewMenu.addItem(NSMenuItem.separator())
        viewMenu.addItem(makeMonitorMenuItem())
        viewItem.submenu = viewMenu

        let winItem = NSMenuItem()
        mainMenu.addItem(winItem)
        let winMenu = NSMenu(title: "窗口")
        winMenu.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        winMenu.addItem(withTitle: "关闭窗口", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        winItem.submenu = winMenu

        NSApp.mainMenu = mainMenu
    }

    private func showLoadingPage(_ text: String) {
        let html = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        html,body{height:100%;margin:0;background:#14161a;color:#e5e7eb;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;}
        .box{height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:14px;}
        .spinner{width:28px;height:28px;border:3px solid #2d3340;border-top-color:#60a5fa;border-radius:50%;animation:spin 1s linear infinite;}
        @keyframes spin{to{transform:rotate(360deg);}}
        .hint{font-size:12px;color:#9ca3af;max-width:560px;text-align:center;line-height:1.7;}
        </style></head><body><div class="box"><div class="spinner"></div><div>\(text)</div>
        <div class="hint">本机服务由 HomeAvServerLauncher 启动（PostgreSQL / Redis / 引擎）。首次启动可能需要数秒；如长时间无响应请查看日志目录，或在下方重试。</div>
        <button onclick="window.homeAvNative && window.homeAvNative.reconnect()" style="padding:8px 16px;border-radius:8px;border:1px solid #4b5563;background:#1f2937;color:#e5e7eb;cursor:pointer;">重试连接</button>
        </div></body></html>
        """
        webView.loadHTMLString(html, baseURL: nil)
    }

    private func errorPage(_ title: String, _ detail: String) {
        let html = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        html,body{height:100%;margin:0;background:#14161a;color:#e5e7eb;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;}
        .box{height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;padding:24px;box-sizing:border-box;text-align:center;}
        .title{font-size:18px;font-weight:600;color:#f87171;} .detail{font-size:13px;color:#9ca3af;max-width:680px;line-height:1.7;word-break:break-all;}
        button{padding:8px 16px;border-radius:8px;border:1px solid #4b5563;background:#1f2937;color:#e5e7eb;cursor:pointer;}
        </style></head><body><div class="box"><div class="title">\(title)</div><div class="detail">\(detail)</div>
        <button onclick="window.homeAvNative && window.homeAvNative.reconnect()">重试</button>
        </div></body></html>
        """
        webView.loadHTMLString(html, baseURL: nil)
    }

    private func loadTargetURL() {
        let cfg = store.read()
        let portal = normalizedPortalUrl(cfg)
        if portal.isEmpty {
            errorPage("未配置服务器地址", "当前为「连接外部服务器」模式，但 launcher.json / desktop.json 中没有 serverUrl。请在桌面设置中填写服务器地址（如 http://<server-ip>:3000）。")
            return
        }
        guard let url = URL(string: portal) else {
            errorPage("服务器地址无效", portal)
            return
        }
        if webView.url?.absoluteString == url.absoluteString {
            webView.reload()
        } else {
            webView.load(URLRequest(url: url))
        }
    }

    private func waitForPortal(_ url: String, timeout: TimeInterval) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if httpReachable(url, timeout: 1.2) { return true }
            Thread.sleep(forTimeInterval: 0.6)
        }
        return false
    }

    // MARK: - Lifecycle / tray actions

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        let cfg = store.read()
        if cfg.desktop.closeBehavior == "exit" {
            NSApp.terminate(nil)
            return false
        }
        hideToTray()
        return false
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        let cfg = store.read()
        if cfg.desktop.stopServiceOnExit && service.isRunning {
            service.stop {
                DispatchQueue.main.async {
                    sender.reply(toApplicationShouldTerminate: true)
                }
            }
            return .terminateLater
        }
        return .terminateNow
    }

    @objc private func trayShowWindow() { showWindow() }

    private func openPortalPath(_ path: String) {
        let cfg = store.read()
        let portal = normalizedPortalUrl(cfg)
        guard let base = URL(string: portal), let url = URL(string: path, relativeTo: base) else { return }
        showWindow()
        webView.load(URLRequest(url: url))
    }

    @objc private func trayOpenBrowse() { openPortalPath("/avplayer") }
    @objc private func trayOpenCrawler() { openPortalPath("/crawler/tasks") }

    @objc private func trayOpenPortal() {
        let cfg = store.read()
        let portal = normalizedPortalUrl(cfg)
        if let url = URL(string: portal), !portal.isEmpty {
            NSWorkspace.shared.open(url)
        }
    }

    @objc private func trayReconnect() {
        let cfg = store.read()
        if !cfg.desktop.startMinimized { showWindow() }
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            let cfg = self.store.read()
            let portal = self.normalizedPortalUrl(cfg)
            if cfg.launcher.mode == "client" {
                if cfg.desktop.autoStartServer {
                    var localOk = false
                    if let rt = self.service.readClientRuntime() {
                        localOk = ServiceManager.localServiceHealth(rt.url, token: rt.token, timeout: 0.8)
                    }
                    if !localOk {
                        self.lastServiceError = self.service.start() ?? ""
                        if self.lastServiceError.isEmpty {
                            let local = self.service.ensureLocalService(timeout: 25)
                            if !local.ok { self.lastServiceError = local.error ?? "本机文件服务未就绪" }
                        }
                    }
                }
            } else if cfg.launcher.mode == "server" && cfg.desktop.autoStartServer {
                if !httpReachable(portal, timeout: 1.2) { self.lastServiceError = self.service.start() ?? "" }
                _ = self.waitForPortal(portal, timeout: 60)
            }
            DispatchQueue.main.async { self.loadTargetURL() }
        }
    }

    @objc private func trayReload() {
        if webView.url?.scheme == "http" || webView.url?.scheme == "https" {
            webView.reload()
        } else {
            loadTargetURL()
        }
    }

    @objc private func trayOpenLogs() {
        try? FileManager.default.createDirectory(at: store.logsDir, withIntermediateDirectories: true)
        NSWorkspace.shared.open(store.logsDir)
    }

    @objc private func trayQuit() {
        NSApp.terminate(nil)
    }

    // MARK: - Native bridge

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.name == "homeav", let body = message.body as? [String: Any] else { return }
        let id = (body["id"] as? NSNumber)?.intValue ?? 0
        let method = body["method"] as? String ?? ""
        let params = body["params"] as? [String: Any] ?? [:]
        if id != 0, let source = message.webView {
            replyTargetsLock.lock()
            replyTargets[id] = WeakWebView(source)
            replyTargetsLock.unlock()
        }
        handleBridge(id: id, method: method, params: params)
    }

    private func reply(_ id: Int, ok: Bool, result: Any? = nil, error: String? = nil) {
        replyTargetsLock.lock()
        let target = replyTargets.removeValue(forKey: id)?.value ?? webView
        replyTargetsLock.unlock()
        let dispatch = {
            var payload: [String: Any] = ["id": id, "ok": ok]
            if ok { payload["result"] = result ?? NSNull() } else { payload["error"] = error ?? "unknown error" }
            guard let data = try? JSONSerialization.data(withJSONObject: payload, options: []),
                  let json = String(data: data, encoding: .utf8) else { return }
            target?.evaluateJavaScript("window.__homeavNativeReply(\(json));", completionHandler: nil)
        }
        if Thread.isMainThread { dispatch() } else { DispatchQueue.main.async(execute: dispatch) }
    }

    private func paramBool(_ params: [String: Any], _ key: String, _ def: Bool) -> Bool {
        if let v = params[key] as? Bool { return v }
        if let n = params[key] as? NSNumber { return n.boolValue }
        return def
    }

    private func paramInt(_ params: [String: Any], _ key: String, _ def: Int) -> Int {
        if let v = params[key] as? Int { return v }
        if let n = params[key] as? NSNumber { return n.intValue }
        if let s = params[key] as? String, let v = Int(s) { return v }
        return def
    }

    private func handleBridge(id: Int, method: String, params: [String: Any]) {
        switch method {
        case "getConfig", "getStatus":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let cfg = self.store.read()
                let portal = self.normalizedPortalUrl(cfg)
                let reachable = portal.isEmpty ? false : httpReachable(portal, timeout: 1.0)
                self.reply(id, ok: true, result: self.makePayload(cfg, reachable: reachable))
            }
        case "saveConfig":
            let cfg = store.read()
            var lu: [String: Any] = [:]
            var du: [String: Any] = [:]
            if let v = params["mode"] as? String {
                lu["mode"] = v.lowercased() == "client" ? "client" : "server"
            }
            if let v = params["serverUrl"] as? String { lu["serverUrl"] = v.trimmingCharacters(in: .whitespacesAndNewlines) }
            if params["portalPort"] != nil {
                let p = paramInt(params, "portalPort", cfg.launcher.portalPort)
                if p <= 0 || p > 65535 { reply(id, ok: false, error: "门户端口无效"); return }
                lu["portalPort"] = p
            }
            if let v = params["closeBehavior"] as? String {
                du["closeBehavior"] = v.lowercased() == "exit" ? "exit" : "tray"
            }
            if params["startMinimized"] != nil { du["startMinimized"] = paramBool(params, "startMinimized", cfg.desktop.startMinimized) }
            if params["autoStartServer"] != nil { du["autoStartServer"] = paramBool(params, "autoStartServer", cfg.desktop.autoStartServer) }
            if params["stopServiceOnExit"] != nil { du["stopServiceOnExit"] = paramBool(params, "stopServiceOnExit", cfg.desktop.stopServiceOnExit) }
            do {
                try store.save(launcherUpdates: lu, desktopUpdates: du)
                let updated = store.read()
                DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                    guard let self = self else { return }
                    let portal = self.normalizedPortalUrl(updated)
                    let reachable = portal.isEmpty ? false : httpReachable(portal, timeout: 1.0)
                    self.reply(id, ok: true, result: self.makePayload(updated, reachable: reachable))
                }
            } catch {
                reply(id, ok: false, error: "保存配置失败：\(error.localizedDescription)")
            }
        case "startService":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let cfg = self.store.read()
                let localMode = cfg.launcher.mode == "client"
                let portal = self.normalizedPortalUrl(cfg)
                if let err = self.service.start() {
                    self.lastServiceError = err
                    self.reply(id, ok: true, result: self.makePayload(cfg, reachable: false, extraError: err))
                    return
                }
                var ok: Bool
                var err = ""
                if localMode {
                    let local = self.service.ensureLocalService(timeout: 30)
                    ok = local.ok
                    err = ok ? "" : (local.error ?? "本机文件服务未就绪")
                } else {
                    ok = self.waitForPortal(portal, timeout: 60)
                    err = ok ? "" : "等待门户 \(portal) 就绪超时"
                }
                self.lastServiceError = err
                let payload = self.makePayload(self.store.read(), reachable: ok, extraError: err)
                if !localMode {
                    DispatchQueue.main.async { self.loadTargetURL() }
                }
                self.reply(id, ok: true, result: payload)
            }
        case "stopService":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                if !self.service.isRunning {
                    let cfg = self.store.read()
                    DispatchQueue.main.async { self.reply(id, ok: true, result: self.makePayload(cfg, reachable: false)) }
                    return
                }
                self.service.stop {
                    let cfg = self.store.read()
                    self.reply(id, ok: true, result: self.makePayload(cfg, reachable: false))
                }
            }
        case "restartService":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let cfg = self.store.read()
                let localMode = cfg.launcher.mode == "client"
                let sem = DispatchSemaphore(value: 0)
                self.service.stop { sem.signal() }
                _ = sem.wait(timeout: .now() + 22)
                let portal = self.normalizedPortalUrl(self.store.read())
                if let err = self.service.start() {
                    self.lastServiceError = err
                    self.reply(id, ok: true, result: self.makePayload(self.store.read(), reachable: false, extraError: err))
                    return
                }
                var ok: Bool
                var err = ""
                if localMode {
                    let local = self.service.ensureLocalService(timeout: 30)
                    ok = local.ok
                    err = ok ? "" : (local.error ?? "本机文件服务未就绪")
                } else {
                    ok = self.waitForPortal(portal, timeout: 60)
                    err = ok ? "" : "等待门户 \(portal) 就绪超时"
                }
                self.lastServiceError = err
                let payload = self.makePayload(self.store.read(), reachable: ok, extraError: err)
                if !localMode {
                    DispatchQueue.main.async { self.loadTargetURL() }
                }
                self.reply(id, ok: true, result: payload)
            }
        case "getLocalService":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let cfg = self.store.read()
                if cfg.launcher.mode != "client" {
                    self.reply(id, ok: true, result: ["ok": false, "mode": "server", "error": "仅 client 模式启用本机文件服务"])
                    return
                }
                let local = self.service.ensureLocalService(timeout: 25)
                if local.ok, let info = local.info {
                    self.reply(id, ok: true, result: [
                        "ok": true,
                        "mode": "client",
                        "url": info.url,
                        "token": info.token,
                        "port": info.port
                    ])
                } else {
                    self.reply(id, ok: true, result: ["ok": false, "mode": "client", "error": local.error ?? "本机文件服务未就绪"])
                }
            }
        case "reconnect":
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                guard let self = self else { return }
                let cfg = self.store.read()
                let portal = self.normalizedPortalUrl(cfg)
                var err = ""
                if cfg.launcher.mode == "client" {
                    var localOk = false
                    if let rt = self.service.readClientRuntime() {
                        localOk = ServiceManager.localServiceHealth(rt.url, token: rt.token, timeout: 0.8)
                    }
                    if cfg.desktop.autoStartServer && !localOk {
                        err = self.service.start() ?? ""
                        if err.isEmpty {
                            let local = self.service.ensureLocalService(timeout: 25)
                            if !local.ok { err = local.error ?? "本机文件服务未就绪" }
                        }
                    }
                    self.lastServiceError = err
                    let payload = self.makePayload(self.store.read(), reachable: false, extraError: err)
                    DispatchQueue.main.async {
                        self.loadTargetURL()
                        self.reply(id, ok: true, result: payload)
                    }
                    return
                }
                if cfg.launcher.mode == "server" && !portal.isEmpty {
                    if cfg.desktop.autoStartServer && !httpReachable(portal, timeout: 1.2) {
                        err = self.service.start() ?? ""
                    }
                    if err.isEmpty || self.service.isRunning {
                        if !self.waitForPortal(portal, timeout: 60) && err.isEmpty { err = "等待门户 \(portal) 就绪超时" }
                    }
                }
                self.lastServiceError = err
                let reachable = !portal.isEmpty && httpReachable(portal, timeout: 1.5)
                let payload = self.makePayload(self.store.read(), reachable: reachable, extraError: err)
                DispatchQueue.main.async {
                    self.loadTargetURL()
                    self.reply(id, ok: true, result: payload)
                }
            }
        case "pickFolder":
            let title = params["title"] as? String ?? "选择文件夹"
            let initial = params["initialPath"] as? String ?? ""
            DispatchQueue.main.async {
                let panel = NSOpenPanel()
                panel.canChooseFiles = false
                panel.canChooseDirectories = true
                panel.allowsMultipleSelection = false
                panel.canCreateDirectories = false
                panel.message = title
                if !initial.isEmpty { panel.directoryURL = URL(fileURLWithPath: initial) }
                panel.begin { resp in
                    if resp == .OK, let url = panel.url {
                        self.reply(id, ok: true, result: ["ok": true, "path": url.path])
                    } else {
                        self.reply(id, ok: true, result: ["ok": false, "cancelled": true, "path": ""])
                    }
                }
            }
        case "quit":
            reply(id, ok: true, result: true)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { NSApp.terminate(nil) }
        case "openExternal":
            guard let s = params["url"] as? String, let url = URL(string: s),
                  let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https" else {
                reply(id, ok: false, error: "仅支持 http/https 链接"); return
            }
            NSWorkspace.shared.open(url)
            reply(id, ok: true, result: true)
        case "openLogs":
            try? FileManager.default.createDirectory(at: store.logsDir, withIntermediateDirectories: true)
            NSWorkspace.shared.open(store.logsDir)
            reply(id, ok: true, result: store.logsDir.path)
        case "reload":
            DispatchQueue.main.async { self.trayReload() }
            reply(id, ok: true, result: true)
        case "showWindow":
            DispatchQueue.main.async { self.showWindow() }
            reply(id, ok: true, result: true)
        case "minimizeWindow":
            DispatchQueue.main.async {
                if let key = NSApp.keyWindow ?? self.window {
                    key.miniaturize(nil)
                }
            }
            reply(id, ok: true, result: true)
        case "hideSpotlight":
            DispatchQueue.main.async { self.hideSpotlightPanel() }
        case "resizeSpotlight":
            let height = paramInt(params, "height", 68)
            DispatchQueue.main.async { self.resizeSpotlightPanel(height: height) }
        default:
            reply(id, ok: false, error: "未知的原生方法：\(method)")
        }
    }

    // MARK: - WKUIDelegate (file upload / window.open)

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping () -> Void) {
        let alert = NSAlert()
        alert.messageText = message
        alert.addButton(withTitle: "确定")
        alert.runModal()
        completionHandler()
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (Bool) -> Void) {
        let alert = NSAlert()
        alert.messageText = message
        alert.addButton(withTitle: "确定")
        alert.addButton(withTitle: "取消")
        completionHandler(alert.runModal() == .alertFirstButtonReturn)
    }

    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping ([URL]?) -> Void) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.begin { resp in
            completionHandler(resp == .OK ? panel.urls : nil)
        }
    }

    /// 判断 URL 是否属于当前门户站点（同 host + 同 port），用于把任务详情等站内链接多开为新窗口。
    private func isInternalPortalURL(_ url: URL) -> Bool {
        guard let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https" else { return false }
        var base = webView?.url
        if base == nil || base?.scheme != "http" && base?.scheme != "https" {
            let cfg = store.read()
            base = URL(string: normalizedPortalUrl(cfg))
        }
        guard let b = base, let bHost = b.host, let uHost = url.host else { return false }
        return uHost.lowercased() == bHost.lowercased() && url.port == b.port
    }

    private func isTaskDetailWindowURL(_ url: URL) -> Bool {
        let p = url.path
        if p == "/crawler/tasks-window" || p.hasPrefix("/crawler/tasks-window/") { return true }
        // 兼容旧版缓存页面：/crawler/tasks/<数字>
        if p.hasPrefix("/crawler/tasks/") {
            let rest = String(p.dropFirst("/crawler/tasks/".count))
            return !rest.isEmpty && rest.allSatisfy { $0.isNumber }
        }
        return false
    }

    private func openChildWindow(configuration: WKWebViewConfiguration, url: URL, isDetail: Bool = false) -> WKWebView {
        let child = WKWebView(frame: .zero, configuration: configuration)
        child.uiDelegate = self
        child.navigationDelegate = self
        child.allowsBackForwardNavigationGestures = true

        let detailFrame: NSRect
        if let vf = NSScreen.main?.visibleFrame {
            let w = min(max(1400, vf.width * 0.88), max(1160, vf.width - 56))
            let h = min(max(880, vf.height * 0.88), max(740, vf.height - 56))
            detailFrame = NSRect(x: 0, y: 0, width: w, height: h)
        } else {
            detailFrame = NSRect(x: 0, y: 0, width: 1440, height: 900)
        }
        let win = NSWindow(
            contentRect: detailFrame,
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        win.title = "HomeAV - 任务详情"
        win.minSize = NSSize(width: 1000, height: 660)
        win.isReleasedWhenClosed = false
        win.contentView = child
        win.center()
        win.makeKeyAndOrderFront(nil)
        childWindows.append(win)
        if isDetail {
            detailWindow = win
            detailWebView = child
        }

        NotificationCenter.default.addObserver(forName: NSWindow.willCloseNotification, object: win, queue: .main) { [weak self, weak win] _ in
            guard let self = self, let win = win else { return }
            self.childWindows.removeAll { $0 === win }
            if self.detailWindow === win {
                self.detailWindow = nil
                self.detailWebView = nil
            }
        }
        // WebKit 会把 navigationAction 的请求加载到返回的 WKWebView 中
        return child
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        if let url = navigationAction.request.url {
            if isInternalPortalURL(url) {
                if isTaskDetailWindowURL(url), let dw = detailWindow, let dv = detailWebView {
                    dv.load(URLRequest(url: url))
                    dw.makeKeyAndOrderFront(nil)
                    NSApp.activate(ignoringOtherApps: true)
                    return nil
                }
                return openChildWindow(configuration: configuration, url: url, isDetail: isTaskDetailWindowURL(url))
            }
            let scheme = url.scheme?.lowercased() ?? ""
            if scheme == "http" || scheme == "https" || ["iina", "potplayer", "vlc", "magnet", "file"].contains(scheme) {
                NSWorkspace.shared.open(url)
            }
        }
        return nil
    }

    // MARK: - WKNavigationDelegate (downloads / external links)

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        if webView === self.spotlightWebView {
            dispatchSpotlightOpenIfReady()
        }
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        if navigationAction.shouldPerformDownload {
            decisionHandler(.download)
            return
        }
        if let url = navigationAction.request.url {
            let scheme = url.scheme?.lowercased() ?? ""
            // 外部播放器 deep-link（iina:// / potplayer:// / vlc://）与 magnet/file 等交给系统处理；
            // WKWebView 自身无法打开自定义 scheme（会报 unsupported URL）。
            if !scheme.isEmpty && scheme != "http" && scheme != "https" && scheme != "about" && scheme != "data" && scheme != "blob" {
                if ["iina", "potplayer", "vlc", "magnet", "file"].contains(scheme) {
                    NSWorkspace.shared.open(url)
                }
                decisionHandler(.cancel)
                return
            }
        }
        if navigationAction.targetFrame == nil, let url = navigationAction.request.url,
           let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https" {
            if isInternalPortalURL(url) {
                decisionHandler(.allow)
                return
            }
            // 仅当不是当前站点时才当作外部链接（某些页面用 target=_blank 打开下载直链）
            NSWorkspace.shared.open(url)
            decisionHandler(.cancel)
            return
        }
        decisionHandler(.allow)
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse, decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        if let http = navigationResponse.response as? HTTPURLResponse {
            let disposition = (http.allHeaderFields["Content-Disposition"] as? String ?? http.value(forHTTPHeaderField: "Content-Disposition") ?? "").lowercased()
            if disposition.contains("attachment") {
                decisionHandler(.download)
                return
            }
        }
        if !navigationResponse.canShowMIMEType {
            decisionHandler(.download)
            return
        }
        decisionHandler(.allow)
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        download.delegate = self
    }

    private func logWebViewError(_ where_: String, _ error: Error) {
        let ns = error as NSError
        let line = "[\(Date())] \(where_) domain=\(ns.domain) code=\(ns.code) desc=\(error.localizedDescription) url=\(webView.url?.absoluteString ?? "")\n"
        try? FileManager.default.createDirectory(at: store.logsDir, withIntermediateDirectories: true)
        let logURL = store.logsDir.appendingPathComponent("desktop-webview.log")
        if let h = try? FileHandle(forWritingTo: logURL) {
            _ = try? h.seekToEnd()
            try? h.write(contentsOf: Data(line.utf8))
            try? h.close()
        }
    }

    private func isBenignNavigationError(_ error: Error) -> Bool {
        let ns = error as NSError
        if ns.code == NSURLErrorCancelled { return true }
        // WebKitErrorDomain 102 = Frame load interrupted by policy change（例如外部 scheme 被取消交给系统打开）
        if ns.domain == "WebKitErrorDomain" && ns.code == 102 { return true }
        return false
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        guard webView === self.webView else { return }
        if isBenignNavigationError(error) { return }
        logWebViewError("didFail", error)
        if !didInitialLoad { return }
        errorPage("无法加载页面", "\(error.localizedDescription)（\(webView.url?.absoluteString ?? "")）")
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        guard webView === self.webView else { return }
        if isBenignNavigationError(error) { return }
        logWebViewError("didFailProvisional", error)
        errorPage("无法连接服务器", "\(error.localizedDescription)（\(webView.url?.absoluteString ?? "")）")
    }

    // MARK: - WKDownloadDelegate

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String, completionHandler: @escaping (URL?) -> Void) {
        let fm = FileManager.default
        let downloads = fm.urls(for: .downloadsDirectory, in: .userDomainMask).first ?? fm.homeDirectoryForCurrentUser
        var dest = downloads.appendingPathComponent(suggestedFilename.isEmpty ? "download" : suggestedFilename)
        let base = dest.deletingPathExtension().lastPathComponent
        let ext = dest.pathExtension
        var i = 1
        while fm.fileExists(atPath: dest.path) {
            let name = ext.isEmpty ? "\(base)-\(i)" : "\(base)-\(i).\(ext)"
            dest = downloads.appendingPathComponent(name)
            i += 1
        }
        completionHandler(dest)
    }

    func downloadDidFinish(_ download: WKDownload) {
        // 下载完成，前台不打断用户
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        NSLog("[HomeAvDesktop] download failed: \(error.localizedDescription)")
    }
}
