import Foundation

struct LauncherConfigData {
    var mode: String = "server"
    var serverUrl: String = ""
    var portalPort: Int = 3000
}

struct DesktopConfigData {
    var closeBehavior: String = "tray"   // "tray" | "exit"
    var startMinimized: Bool = false
    var autoStartServer: Bool = true
    var stopServiceOnExit: Bool = true
}

struct FullDesktopConfig {
    var dataDir: URL
    var launcher: LauncherConfigData
    var desktop: DesktopConfigData
    var rawLauncher: [String: Any]
    var rawDesktop: [String: Any]
}

final class DesktopConfigStore {
    let dataDir: URL
    let launcherURL: URL
    let desktopURL: URL
    let logsDir: URL

    init() {
        let env = ProcessInfo.processInfo.environment
        if let custom = env["HOMEAV_DATA_DIR"], !custom.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            dataDir = URL(fileURLWithPath: (custom as NSString).expandingTildeInPath, isDirectory: true)
        } else {
            let home = FileManager.default.homeDirectoryForCurrentUser
            dataDir = home.appendingPathComponent("Library/Application Support/HomeAvServer", isDirectory: true)
        }
        launcherURL = dataDir.appendingPathComponent("launcher.json")
        desktopURL = dataDir.appendingPathComponent("desktop.json")
        logsDir = dataDir.appendingPathComponent("logs", isDirectory: true)
        try? FileManager.default.createDirectory(at: dataDir, withIntermediateDirectories: true)
        try? FileManager.default.createDirectory(at: logsDir, withIntermediateDirectories: true)
    }

    private func readDict(_ url: URL) -> [String: Any] {
        guard let data = try? Data(contentsOf: url),
              let obj = try? JSONSerialization.jsonObject(with: data),
              let dict = obj as? [String: Any] else { return [:] }
        return dict
    }

    private func writeDict(_ dict: [String: Any], to url: URL) throws {
        let data = try JSONSerialization.data(withJSONObject: dict, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }

    private func str(_ d: [String: Any], _ key: String, _ def: String = "") -> String {
        if let v = d[key] as? String { return v }
        return def
    }

    private func int(_ d: [String: Any], _ key: String, _ def: Int) -> Int {
        if let v = d[key] as? Int { return v }
        if let n = d[key] as? NSNumber { return n.intValue }
        return def
    }

    private func bool(_ d: [String: Any], _ key: String, _ def: Bool) -> Bool {
        if let v = d[key] as? Bool { return v }
        if let n = d[key] as? NSNumber { return n.boolValue }
        return def
    }

    func read() -> FullDesktopConfig {
        let rawL = readDict(launcherURL)
        let rawD = readDict(desktopURL)
        let mode = str(rawL, "mode", "server").lowercased() == "client" ? "client" : "server"
        let launcher = LauncherConfigData(
            mode: mode,
            serverUrl: str(rawL, "serverUrl", ""),
            portalPort: int(rawL, "portalPort", int(rawL, "PortalPort", 3000))
        )
        let close = str(rawD, "closeBehavior", "tray").lowercased() == "exit" ? "exit" : "tray"
        let desktop = DesktopConfigData(
            closeBehavior: close,
            startMinimized: bool(rawD, "startMinimized", false),
            autoStartServer: bool(rawD, "autoStartServer", true),
            stopServiceOnExit: bool(rawD, "stopServiceOnExit", true)
        )
        return FullDesktopConfig(dataDir: dataDir, launcher: launcher, desktop: desktop, rawLauncher: rawL, rawDesktop: rawD)
    }

    /// 合并写入：保留 launcher.json / desktop.json 中不属于桌面壳的其他字段。
    func save(launcherUpdates: [String: Any], desktopUpdates: [String: Any]) throws {
        if !launcherUpdates.isEmpty {
            var raw = readDict(launcherURL)
            for (k, v) in launcherUpdates { raw[k] = v }
            try writeDict(raw, to: launcherURL)
        }
        if !desktopUpdates.isEmpty {
            var raw = readDict(desktopURL)
            for (k, v) in desktopUpdates { raw[k] = v }
            try writeDict(raw, to: desktopURL)
        }
    }

    func normalizedPortalUrl(_ cfg: FullDesktopConfig) -> String {
        if cfg.launcher.mode == "client" {
            var u = cfg.launcher.serverUrl.trimmingCharacters(in: .whitespacesAndNewlines)
            if u.isEmpty { return "" }
            if !u.lowercased().hasPrefix("http://") && !u.lowercased().hasPrefix("https://") { u = "http://" + u }
            return u
        }
        return "http://127.0.0.1:\(cfg.launcher.portalPort)/"
    }
}
