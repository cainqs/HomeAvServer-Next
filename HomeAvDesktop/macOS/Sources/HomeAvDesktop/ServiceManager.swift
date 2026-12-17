import Foundation

/// 启动/停止 HomeAvServerLauncher（server 模式）。优先通过 stdin 写入 quit 优雅停机，
/// 超时再 terminate / SIGKILL，避免 PostgreSQL/Redis/引擎成为孤儿进程。
final class ServiceManager {
    let store: DesktopConfigStore
    private var process: Process?
    private var stdinPipe: Pipe?
    private var logHandle: FileHandle?
    private let queue = DispatchQueue(label: "homeav.desktop.service")

    init(store: DesktopConfigStore) {
        self.store = store
    }

    var isRunning: Bool {
        queue.sync { process?.isRunning ?? false }
    }

    var pid: Int32? {
        queue.sync { (process?.isRunning ?? false) ? process?.processIdentifier : nil }
    }

    private func isExecutable(_ path: String) -> Bool {
        var isDir: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &isDir) && !isDir.boolValue && FileManager.default.isExecutableFile(atPath: path)
    }

    private func findOnPath(_ name: String) -> String? {
        let path = ProcessInfo.processInfo.environment["PATH"] ?? ""
        for dir in path.split(separator: ":") {
            let p = String(dir) + "/" + name
            if isExecutable(p) { return p }
        }
        return nil
    }

    /// 返回可执行文件路径与前置参数（.dll 形态时前置 dotnet）。
    func resolveLauncher() -> (exe: String, prefix: [String], display: String)? {
        let fm = FileManager.default
        var candidates: [String] = []
        let env = ProcessInfo.processInfo.environment

        if let p = env["HOMEAV_LAUNCHER"], !p.trimmingCharacters(in: .whitespaces).isEmpty {
            var expanded = (p as NSString).expandingTildeInPath
            var isDir: ObjCBool = false
            if fm.fileExists(atPath: expanded, isDirectory: &isDir), isDir.boolValue {
                expanded += "/HomeAvServerLauncher"
            }
            candidates.append(expanded)
        }

        let bundleURL = Bundle.main.bundleURL
        let bundleParent = bundleURL.deletingLastPathComponent()
        let bundleMacOS = bundleURL.appendingPathComponent("Contents/MacOS/HomeAvServerLauncher")
        candidates.append(bundleParent.appendingPathComponent("HomeAvServerLauncher").path)
        candidates.append(bundleParent.appendingPathComponent("launcher/HomeAvServerLauncher").path)
        candidates.append(bundleParent.appendingPathComponent("HomeAvServerLauncher.dll").path)
        candidates.append(bundleMacOS.path)

        let home = fm.homeDirectoryForCurrentUser.path
        candidates.append("\(home)/Code/HomeAvServer-Next/publish/launcher-osx-arm64/HomeAvServerLauncher")
        candidates.append("\(home)/Code/HomeAvServer-Next/HomeAvServerLauncher/bin/Debug/net10.0/HomeAvServerLauncher")
        candidates.append("\(home)/Code/HomeAvServer-Next/HomeAvServerLauncher/bin/Release/net10.0/HomeAvServerLauncher")
        candidates.append("\(home)/Code/HomeAvServer-Next/HomeAvServerLauncher/bin/Debug/net10.0/HomeAvServerLauncher.dll")
        candidates.append("\(home)/Server/HomeAvServerLauncher")

        let cwd = fm.currentDirectoryPath
        candidates.append("\(cwd)/publish/launcher-osx-arm64/HomeAvServerLauncher")
        candidates.append("\(cwd)/HomeAvServerLauncher/bin/Debug/net10.0/HomeAvServerLauncher")

        for c in candidates where !c.isEmpty {
            if c.lowercased().hasSuffix(".dll") {
                if fm.fileExists(atPath: c) {
                    if let dotnet = resolveDotnet() {
                        return (dotnet, [c], c)
                    }
                }
            } else if isExecutable(c) {
                return (c, [], c)
            }
        }
        if let onPath = findOnPath("HomeAvServerLauncher") {
            return (onPath, [], onPath)
        }
        return nil
    }

    private func resolveDotnet() -> String? {
        let env = ProcessInfo.processInfo.environment
        if let p = env["HOMEAV_DOTNET"], isExecutable(p) { return p }
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        let local = "\(home)/.dotnet/dotnet"
        if isExecutable(local) { return local }
        for p in ["/usr/local/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet"] where isExecutable(p) { return p }
        return findOnPath("dotnet")
    }

    private func openLogFile() -> FileHandle? {
        let url = store.logsDir.appendingPathComponent("desktop-service.log")
        if !FileManager.default.fileExists(atPath: url.path) {
            FileManager.default.createFile(atPath: url.path, contents: nil)
        }
        guard let h = try? FileHandle(forWritingTo: url) else { return nil }
        _ = try? h.seekToEnd()
        return h
    }

    /// 启动本机服务（server：完整服务；client：本机文件服务）。返回错误描述，成功返回 nil。
    func start() -> String? {
        if isRunning { return nil }
        guard let resolved = resolveLauncher() else {
            return "未找到 HomeAvServerLauncher。请把它放到应用同目录，或设置环境变量 HOMEAV_LAUNCHER。"
        }
        try? FileManager.default.createDirectory(at: store.logsDir, withIntermediateDirectories: true)
        let log = openLogFile()
        let cfg = store.read()
        let mode = cfg.launcher.mode == "client" ? "client" : "server"
        var args = resolved.prefix + ["--mode", mode, "--no-open", "--data-dir", store.dataDir.path]
        if mode == "client" {
            args += ["--server-url", cfg.launcher.serverUrl]
        }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: resolved.exe)
        p.arguments = args
        let input = Pipe()
        p.standardInput = input
        if let log = log {
            p.standardOutput = log
            p.standardError = log
        }
        do {
            try p.run()
        } catch {
            try? log?.close()
            return "启动 HomeAvServerLauncher 失败：\(error.localizedDescription)"
        }
        queue.sync {
            self.process = p
            self.stdinPipe = input
            self.logHandle = log
        }
        return nil
    }

    /// 停止当前由本应用拉起的服务（异步回调在主线程）。
    func stop(completion: @escaping () -> Void) {
        queue.async {
            let p: Process? = self.process
            let pipe = self.stdinPipe
            if let p = p, p.isRunning {
                if let h = pipe?.fileHandleForWriting {
                    try? h.write(contentsOf: Data("quit\n".utf8))
                    try? h.close()
                }
                let deadline = Date().addingTimeInterval(9)
                while p.isRunning && Date() < deadline {
                    Thread.sleep(forTimeInterval: 0.2)
                }
                if p.isRunning {
                    p.terminate()
                    let d2 = Date().addingTimeInterval(5)
                    while p.isRunning && Date() < d2 {
                        Thread.sleep(forTimeInterval: 0.2)
                    }
                }
                if p.isRunning {
                    kill(p.processIdentifier, SIGKILL)
                    Thread.sleep(forTimeInterval: 0.3)
                }
            }
            try? self.logHandle?.close()
            self.process = nil
            self.stdinPipe = nil
            self.logHandle = nil
            DispatchQueue.main.async { completion() }
        }
    }

    func stopSync(timeout: TimeInterval = 15) {
        let sem = DispatchSemaphore(value: 0)
        stop { sem.signal() }
        _ = sem.wait(timeout: .now() + timeout)
    }

    // MARK: - 客户端模式：本机文件服务（client-files）运行时信息与健康检查

    struct ClientRuntimeInfo {
        let port: Int
        let token: String
        let url: String
    }

    var clientRuntimePath: URL {
        store.dataDir.appendingPathComponent("client-files-runtime.json")
    }

    func readClientRuntime() -> ClientRuntimeInfo? {
        guard let data = try? Data(contentsOf: clientRuntimePath),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let port = (obj["port"] as? NSNumber)?.intValue, port > 0,
              let token = obj["token"] as? String, !token.isEmpty else { return nil }
        return ClientRuntimeInfo(port: port, token: token, url: "http://127.0.0.1:\(port)")
    }

    static func localServiceHealth(_ url: String, token: String, timeout: TimeInterval = 1.2) -> Bool {
        guard let u = URL(string: url.trimmingCharacters(in: CharacterSet(charactersIn: "/")) + "/api/local/health") else { return false }
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = timeout
        cfg.timeoutIntervalForResource = timeout
        cfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        let session = URLSession(configuration: cfg)
        let sem = DispatchSemaphore(value: 0)
        var ok = false
        var req = URLRequest(url: u, timeoutInterval: timeout)
        req.httpMethod = "GET"
        req.setValue(token, forHTTPHeaderField: "X-Local-Token")
        let task = session.dataTask(with: req) { _, resp, _ in
            if let http = resp as? HTTPURLResponse, http.statusCode >= 200 && http.statusCode < 300 { ok = true }
            sem.signal()
        }
        task.resume()
        _ = sem.wait(timeout: .now() + timeout + 0.6)
        session.invalidateAndCancel()
        return ok
    }

    func ensureLocalService(timeout: TimeInterval) -> (ok: Bool, info: ClientRuntimeInfo?, error: String?) {
        if let rt = readClientRuntime(), ServiceManager.localServiceHealth(rt.url, token: rt.token, timeout: 0.8) {
            return (true, rt, nil)
        }
        if !isRunning {
            if let err = start() { return (false, nil, err) }
        }
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if let rt = readClientRuntime(), ServiceManager.localServiceHealth(rt.url, token: rt.token, timeout: 0.8) {
                return (true, rt, nil)
            }
            if !isRunning { return (false, nil, "本机文件服务进程已退出（请查看日志）") }
            Thread.sleep(forTimeInterval: 0.3)
        }
        return (false, nil, "等待本机文件服务就绪超时（请查看日志）")
    }
}

func httpReachable(_ urlString: String, timeout: TimeInterval = 1.5) -> Bool {
    guard let url = URL(string: urlString) else { return false }
    let cfg = URLSessionConfiguration.ephemeral
    cfg.timeoutIntervalForRequest = timeout
    cfg.timeoutIntervalForResource = timeout
    cfg.requestCachePolicy = .reloadIgnoringLocalAndRemoteCacheData
    let session = URLSession(configuration: cfg)
    let sem = DispatchSemaphore(value: 0)
    var ok = false
    var req = URLRequest(url: url, timeoutInterval: timeout)
    req.httpMethod = "GET"
    let task = session.dataTask(with: req) { _, resp, _ in
        if let http = resp as? HTTPURLResponse, http.statusCode > 0 && http.statusCode < 500 { ok = true }
        sem.signal()
    }
    task.resume()
    _ = sem.wait(timeout: .now() + timeout + 0.6)
    session.invalidateAndCancel()
    return ok
}
