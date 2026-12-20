import AppKit
import WebKit

private let countLock = NSLock()
private var activeCount: Int32 = 0

// WebKit otherwise suspends requestAnimationFrame when AppKit marks an off-screen
// render host occluded. This public NSWindow override keeps only the render view active;
// the actual window remains outside the display and never becomes key.
private final class BrowserRenderWindow: NSWindow {
    override var occlusionState: NSWindow.OcclusionState { .visible }
}

// The view and WebKit callbacks stay on AppKit's main queue. Only immutable pixel
// buffers and a small state code cross the lock to the managed mixer worker.
private final class BrowserCapture: NSObject, WKNavigationDelegate, WKUIDelegate {
    let url: URL
    let css: String
    let width: Int
    let height: Int
    let interval: Int
    let profile: UUID?
    private let lock = NSLock()
    private var pixels = Data()
    private var sequence: Int64 = 0
    private var state: Int32 = 0
    private var closed = false
    private var generation = 0
    private var nextSnapshot = DispatchTime.now()
    // A reload can reopen the same profile before WebKit has committed its cookies.
    // Hand off only the data store, on the main queue. Never retain the view or a private session.
    private static var recentStores: [UUID: (store: WKWebsiteDataStore, expires: DispatchTime)] = [:]
    private var view: WKWebView?
    private var window: NSWindow?
    private var store: WKContentRuleListStore?
    private let directory = FileManager.default.temporaryDirectory.appendingPathComponent("haishinkit-browser-" + UUID().uuidString)

    init(url: URL, css: String, width: Int, height: Int, interval: Int, profile: UUID?) {
        self.interval = interval; self.profile = profile
        self.url = url; self.css = css; self.width = width; self.height = height
        super.init()
        countLock.lock(); activeCount += 1; countLock.unlock()
    }
    func allowed(_ target: URL) -> Bool {
        guard target.user == nil, target.password == nil, let scheme = target.scheme?.lowercased(),
              scheme == "http" || scheme == "https", let host = target.host?.lowercased() else { return false }
        func local(_ host: String) -> Bool {
            host == "localhost" || host == "::1" || host == "[::1]" || host.hasPrefix("127.") ||
                host.hasPrefix("::ffff:127.") || host.hasPrefix("[::ffff:127.")
        }
        if local(url.host?.lowercased() ?? "") {
            return local(host) && host == url.host?.lowercased() && scheme == url.scheme?.lowercased() &&
                (target.port ?? (scheme == "https" ? 443 : 80)) == (url.port ?? (scheme == "https" ? 443 : 80))
        }
        return scheme == "https" && !local(host)
    }
    private func setState(_ value: Int32) { lock.lock(); state = value; lock.unlock() }
    func getState() -> Int32 { lock.lock(); defer { lock.unlock() }; return state }
    func copy(_ buffer: UnsafeMutablePointer<UInt8>, capacity: Int, after: Int64, result: UnsafeMutablePointer<Int64>) -> Int32 {
        lock.lock(); defer { lock.unlock() }
        guard sequence > after, !pixels.isEmpty, pixels.count <= capacity else { return 0 }
        pixels.copyBytes(to: buffer, count: pixels.count); result.pointee = sequence
        return Int32(pixels.count)
    }
    func start() {
        guard !closed, allowed(url) else { setState(2); return }
        do { try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true) }
        catch { setState(3); return }
        let ruleStore = WKContentRuleListStore(url: directory)
        store = ruleStore
        let origin = URLComponents(url: url, resolvingAgainstBaseURL: false)!
        let local = url.host == "localhost" || url.host?.hasPrefix("127.") == true || url.host == "[::1]" || url.host == "::1"
        let prefix = origin.scheme! + "://" + origin.host! + (origin.port.map { ":\($0)" } ?? "")
        var rules: [[String: Any]] = [
            ["trigger": ["url-filter": ".*"], "action": ["type": "block"]]
        ]
        func allow(_ prefix: String) {
            rules.append(["trigger": ["url-filter": "^" + NSRegularExpression.escapedPattern(for: prefix) + "/"],
                          "action": ["type": "ignore-previous-rules"]])
        }
        if local {
            allow(prefix)
            let socketScheme = origin.scheme == "https" ? "wss" : "ws"
            allow(socketScheme + "://" + origin.host! + (origin.port.map { ":\($0)" } ?? ""))
        } else {
            // Content blocker regexes deliberately use separate rules: WebKit does not support alternation.
            for scheme in ["https", "wss"] {
                rules.append(["trigger": ["url-filter": "^" + scheme + "://"], "action": ["type": "ignore-previous-rules"]])
            }
            for scheme in ["https", "wss"] {
                for host in ["localhost\\.?", "127\\.[0-9.]+", "\\[::1\\]", "\\[::ffff:[0-9a-f:.]+\\]"] {
                    rules.append(["trigger": ["url-filter": "^" + scheme + "://" + host + "[:/]"], "action": ["type": "block"]])
                }
            }
        }
        guard let data = try? JSONSerialization.data(withJSONObject: rules), let json = String(data: data, encoding: .utf8) else { setState(3); return }
        let ruleDirectory = directory
        ruleStore?.compileContentRuleList(forIdentifier: "haishinkit-browser", encodedContentRuleList: json) { [weak self] list, _ in
            guard let self = self, !self.closed else {
                try? FileManager.default.removeItem(at: ruleDirectory)
                return
            }
            guard let list = list else { self.setState(3); return }
            self.open(list)
        }
    }
    private func open(_ rules: WKContentRuleList) {
        let config = WKWebViewConfiguration()
        if let profile = profile {
            guard #available(macOS 14.0, *) else { setState(3); return }
            config.websiteDataStore = Self.recentStores.removeValue(forKey: profile)?.store
                ?? WKWebsiteDataStore(forIdentifier: profile)
        } else {
            config.websiteDataStore = .nonPersistent()
        }
        config.mediaTypesRequiringUserActionForPlayback = .all
        config.preferences.javaScriptCanOpenWindowsAutomatically = false
        config.userContentController.add(rules)
        let cssJSON = String(data: try! JSONSerialization.data(withJSONObject: css, options: .fragmentsAllowed), encoding: .utf8)!
        let script = """
        (() => { const sheet = new CSSStyleSheet(); sheet.replaceSync(\(cssJSON));
        document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet]; })();
        """
        config.userContentController.addUserScript(WKUserScript(source: script, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        let browser = WKWebView(frame: NSRect(x: 0, y: 0, width: width, height: height), configuration: config)
        browser.setValue(false, forKey: "drawsBackground")
        browser.navigationDelegate = self; browser.uiDelegate = self
        // Host off screen so WebKit keeps a live rendering surface without taking focus.
        let host = BrowserRenderWindow(contentRect: NSRect(x: -20000, y: -20000, width: width, height: height), styleMask: .borderless, backing: .buffered, defer: false)
        host.isExcludedFromWindowsMenu = true
        host.isReleasedWhenClosed = false; host.ignoresMouseEvents = true
        host.collectionBehavior = [.stationary, .ignoresCycle]
        host.backgroundColor = .clear; host.isOpaque = false; host.hasShadow = false
        host.contentView = browser; host.orderBack(nil)
        view = browser; window = host
        browser.load(URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 15))
    }
    func webView(_ webView: WKWebView, didStartProvisionalNavigation navigation: WKNavigation!) { generation += 1 }
    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { snapshot(generation) }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { setState(3) }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { setState(3) }
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { setState(3) }
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(navigationAction.request.url.map(allowed) == true && navigationAction.targetFrame != nil ? .allow : .cancel)
    }
    func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse, decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        decisionHandler(navigationResponse.canShowMIMEType ? .allow : .cancel)
    }
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? { nil }
    func webView(_ webView: WKWebView, requestMediaCapturePermissionFor origin: WKSecurityOrigin, initiatedByFrame frame: WKFrameInfo, type: WKMediaCaptureType, decisionHandler: @escaping (WKPermissionDecision) -> Void) { decisionHandler(.deny) }
    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping () -> Void) { completionHandler() }
    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (Bool) -> Void) { completionHandler(false) }
    func webView(_ webView: WKWebView, runJavaScriptTextInputPanelWithPrompt prompt: String, defaultText: String?, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (String?) -> Void) { completionHandler(nil) }
    func webView(_ webView: WKWebView, didReceive challenge: URLAuthenticationChallenge, completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        completionHandler(challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust ? .performDefaultHandling : .cancelAuthenticationChallenge, nil)
    }
    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping ([URL]?) -> Void) { completionHandler(nil) }
    private func snapshot(_ captureGeneration: Int) {
        guard !closed, captureGeneration == generation, let view = view, view.url.map(allowed) == true, getState() != 3 else { return }
        // Navigation invalidates the previous timer, but not the capture deadline.
        if DispatchTime.now() < nextSnapshot {
            DispatchQueue.main.asyncAfter(deadline: nextSnapshot) { [weak self] in self?.snapshot(captureGeneration) }
            return
        }
        let config = WKSnapshotConfiguration(); config.rect = CGRect(x: 0, y: 0, width: width, height: height)
        config.snapshotWidth = NSNumber(value: width); config.afterScreenUpdates = true
        nextSnapshot = DispatchTime.now() + .milliseconds(interval)
        view.takeSnapshot(with: config) { [weak self] image, _ in
            guard let self = self, !self.closed, captureGeneration == self.generation else { return }
            if let image = image, let cg = image.cgImage(forProposedRect: nil, context: nil, hints: nil) {
                var data = Data(count: self.width * self.height * 4)
                let rendered = data.withUnsafeMutableBytes { bytes -> Bool in
                    guard let context = CGContext(data: bytes.baseAddress, width: self.width, height: self.height,
                        bitsPerComponent: 8, bytesPerRow: self.width * 4, space: CGColorSpaceCreateDeviceRGB(),
                        bitmapInfo: CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.premultipliedFirst.rawValue) else { return false }
                    context.draw(cg, in: CGRect(x: 0, y: 0, width: self.width, height: self.height))
                    return true
                }
                if rendered {
                    self.lock.lock(); self.pixels = data; self.sequence += 1; self.state = 1; self.lock.unlock()
                } else { self.setState(3) }
            } else { self.setState(3) }
            DispatchQueue.main.asyncAfter(deadline: self.nextSnapshot) { [weak self] in self?.snapshot(captureGeneration) }
        }
    }
    func close() {
        guard !closed else { return }; closed = true
        if let profile, let store = view?.configuration.websiteDataStore {
            let expires = DispatchTime.now() + .seconds(2)
            Self.recentStores[profile] = (store, expires)
            DispatchQueue.main.asyncAfter(deadline: expires) {
                if Self.recentStores[profile]?.expires == expires { Self.recentStores.removeValue(forKey: profile) }
            }
        }
        view?.stopLoading(); view?.navigationDelegate = nil; view?.uiDelegate = nil
        window?.orderOut(nil); window?.close(); window = nil; view = nil; store = nil
        try? FileManager.default.removeItem(at: directory)
        lock.lock(); state = 4; pixels.removeAll(); lock.unlock()
        countLock.lock(); activeCount -= 1; countLock.unlock()
    }
}

@_cdecl("hk_browser_create")
public func createBrowser(_ url: UnsafePointer<CChar>?, _ css: UnsafePointer<CChar>?, _ width: Int32, _ height: Int32) -> UnsafeMutableRawPointer? {
    createConfiguredBrowser(url, css, width, height, 200, nil)
}
@_cdecl("hk_browser_create_configured")
public func createConfiguredBrowser(_ url: UnsafePointer<CChar>?, _ css: UnsafePointer<CChar>?, _ width: Int32,
    _ height: Int32, _ interval: Int32, _ profile: UnsafePointer<CChar>?) -> UnsafeMutableRawPointer? {
    let identifier = profile.flatMap { UUID(uuidString: String(cString: $0)) }
    guard (16...10000).contains(interval),
          profile == nil || (identifier != nil && identifier?.uuidString != "00000000-0000-0000-0000-000000000000") else { return nil }
    guard let url = url, let address = URL(string: String(cString: url)), width >= 32, height >= 32, width <= 1280, height <= 720 else { return nil }
    let session = BrowserCapture(url: address, css: css.map { String(cString: $0) } ?? "", width: Int(width), height: Int(height), interval: Int(interval), profile: identifier)
    DispatchQueue.main.async { session.start() }
    return Unmanaged.passRetained(session).toOpaque()
}
@_cdecl("hk_browser_state")
public func browserState(_ handle: UnsafeMutableRawPointer) -> Int32 { Unmanaged<BrowserCapture>.fromOpaque(handle).takeUnretainedValue().getState() }
@_cdecl("hk_browser_copy_frame")
public func copyBrowser(_ handle: UnsafeMutableRawPointer, _ buffer: UnsafeMutablePointer<UInt8>, _ capacity: Int32, _ after: Int64, _ sequence: UnsafeMutablePointer<Int64>) -> Int32 {
    Unmanaged<BrowserCapture>.fromOpaque(handle).takeUnretainedValue().copy(buffer, capacity: Int(capacity), after: after, result: sequence)
}
@_cdecl("hk_browser_free")
public func freeBrowser(_ handle: UnsafeMutableRawPointer) {
    let session = Unmanaged<BrowserCapture>.fromOpaque(handle).takeRetainedValue()
    if Thread.isMainThread { session.close() }
    else { DispatchQueue.main.sync { session.close() } }
}
@_cdecl("hk_browser_active_count")
public func browserActiveCount() -> Int32 { countLock.lock(); defer { countLock.unlock() }; return activeCount }
