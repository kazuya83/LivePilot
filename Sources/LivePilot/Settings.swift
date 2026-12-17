import Foundation
import Security

/// 設定。メニューから変えられるものと、`defaults write dev.livepilot.app <キー> <値>` で変えるものがある。
enum Settings {
    private static let d = UserDefaults.standard

    static var model: String {
        get { d.string(forKey: "model") ?? "claude-opus-5-5" }
        set { d.set(newValue, forKey: "model") }
    }
    /// low / medium / high。速さを優先して low を既定にしている。
    static var effort: String { d.string(forKey: "effort") ?? "low" }
    static var fastMode: Bool {
        get { d.bool(forKey: "fastMode") }
        set { d.set(newValue, forKey: "fastMode") }
    }
    static var speakReplies: Bool {
        get { d.bool(forKey: "speakReplies") }
        set { d.set(newValue, forKey: "speakReplies") }
    }
    /// 安全上の理由で断られたときに、別のモデルで続ける仕組みを使うか。
    static var fallbacks: Bool {
        get { d.object(forKey: "fallbacks") as? Bool ?? true }
        set { d.set(newValue, forKey: "fallbacks") }
    }
    /// Claude に送るコマの長辺（ピクセル）。
    static var maxLongEdge: Int { positive("maxLongEdge", 1440) }
    /// 画面を取り込む速さ（1 秒あたりのコマ数）。
    static var framesPerSecond: Int { positive("framesPerSecond", 5) }
    static var maxSteps: Int { positive("maxSteps", 40) }
    static var locale: String { d.string(forKey: "locale") ?? "ja-JP" }
    /// 文字起こしがこの秒数動かなければ、話の途中でも先読みを始める。
    static var speculateAfter: Double { positiveDouble("speculateAfter", 0.25) }
    /// 文字起こしがこの秒数動かなければ、言い終わったと見なして動き始める。
    static var commitAfter: Double { positiveDouble("commitAfter", 0.7) }

    static var baseURL: String {
        ProcessInfo.processInfo.environment["ANTHROPIC_BASE_URL"] ?? "https://api.anthropic.com"
    }

    /// Claude へのつなぎ方。auto は、API キーがあればそれを、無ければ Claude Code を使う。
    enum Backend: String { case auto, api, claudeCode }

    static var backend: Backend {
        get { Backend(rawValue: d.string(forKey: "backend") ?? "") ?? .auto }
        set { d.set(newValue.rawValue, forKey: "backend") }
    }
    /// claude コマンドの場所。指定しなければ自動で探す。
    static var claudeCodePath: String? {
        let path = d.string(forKey: "claudeCodePath") ?? ""
        return path.isEmpty ? nil : path
    }
    static var resolvedBackend: Backend {
        if backend != .auto { return backend }
        return apiKey == nil && ClaudeCodeSession.findExecutable() != nil ? .claudeCode : .api
    }

    static var apiKey: String? {
        if let env = ProcessInfo.processInfo.environment["ANTHROPIC_API_KEY"], !env.isEmpty { return env }
        return Keychain.load()
    }

    private static func positive(_ key: String, _ fallback: Int) -> Int {
        let v = d.integer(forKey: key)
        return v > 0 ? v : fallback
    }

    private static func positiveDouble(_ key: String, _ fallback: Double) -> Double {
        let v = d.double(forKey: key)
        return v > 0 ? v : fallback
    }
}

/// API キーは Mac のキーチェーンに入れる。
enum Keychain {
    private static let query: [String: Any] = [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "dev.livepilot.app",
        kSecAttrAccount as String: "anthropic-api-key",
    ]

    static func load() -> String? {
        var q = query
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return String(data: data, encoding: .utf8)
    }

    @discardableResult
    static func save(_ key: String) -> Bool {
        SecItemDelete(query as CFDictionary)
        guard !key.isEmpty else { return true }
        var q = query
        q[kSecValueData as String] = Data(key.utf8)
        return SecItemAdd(q as CFDictionary, nil) == errSecSuccess
    }
}

/// ~/Library/Logs/LivePilot/livepilot.log に書く。
enum Log {
    private static let queue = DispatchQueue(label: "livepilot.log")
    private static let url: URL = {
        let dir = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/LivePilot")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("livepilot.log")
    }()
    private static let formatter: ISO8601DateFormatter = ISO8601DateFormatter()

    static func write(_ message: String) {
        let line = "\(formatter.string(from: Date())) \(message)\n"
        queue.async {
            if let handle = try? FileHandle(forWritingTo: url) {
                defer { try? handle.close() }
                _ = try? handle.seekToEnd()
                try? handle.write(contentsOf: Data(line.utf8))
            } else {
                try? Data(line.utf8).write(to: url)
            }
        }
    }
}
