import Foundation

/// 途中経過の文字起こしを見て、「先読みで Claude に投げる」「言い終わったと見なす」を決める。
///
/// - 文字が `speculateAfter` 秒動かなければ、まだ話の途中でも先読みを始める（speculate）。
/// - そのあと文字が変われば先読みを捨てる（revise）。
/// - `commitAfter` 秒動かなければ言い終わりと見なす（commit）。先読みと同じ文なら、その結果をそのまま使える。
public struct UtteranceTracker {
    public enum Event: Equatable {
        case speculate(String)
        case revise
        case commit(String)
    }

    public var speculateAfter: TimeInterval
    public var commitAfter: TimeInterval
    public var minCharacters: Int

    private var text = ""
    private var lastChange: TimeInterval = 0
    private var speculated: String?

    public init(speculateAfter: TimeInterval = 0.25, commitAfter: TimeInterval = 0.7, minCharacters: Int = 2) {
        self.speculateAfter = speculateAfter
        self.commitAfter = commitAfter
        self.minCharacters = minCharacters
    }

    public var currentText: String { text }

    public mutating func reset() {
        text = ""
        speculated = nil
    }

    /// 文字起こしの途中経過が届いた。
    public mutating func partial(_ raw: String, at now: TimeInterval) -> [Event] {
        let incoming = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard incoming != text else { return [] }
        text = incoming
        lastChange = now
        if speculated != nil {
            speculated = nil
            return [.revise]
        }
        return []
    }

    /// 認識側が「これで確定」と言ってきたとき。待たずに言い終わりにする。
    public mutating func finalize() -> [Event] {
        guard text.count >= minCharacters else { reset(); return [] }
        let done = text
        reset()
        return [.commit(done)]
    }

    /// 定期的に呼ぶ。
    public mutating func tick(at now: TimeInterval) -> [Event] {
        guard text.count >= minCharacters else { return [] }
        let quiet = now - lastChange
        if quiet >= commitAfter {
            let done = text
            reset()
            return [.commit(done)]
        }
        if quiet >= speculateAfter, speculated == nil {
            speculated = text
            return [.speculate(text)]
        }
        return []
    }
}

/// 「止めて」のような、Claude に聞くまでもなくその場で止める言葉。
public enum StopWords {
    static let words = ["ストップ", "すとっぷ", "止めて", "とめて", "やめて", "中止", "待って", "まって", "stop", "cancel"]

    public static func isStopCommand(_ text: String) -> Bool {
        let t = text.lowercased().trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: "。、.!！?？"))
        guard !t.isEmpty, t.count <= 10 else { return false }
        return words.contains { t.contains($0) }
    }
}

/// 発話をまたいで Claude に渡す、短い作業の記録。会話そのものは発話ごとに新しく始める。
public struct ActivityLog {
    public private(set) var entries: [String] = []
    public var limit: Int

    public init(limit: Int = 8) { self.limit = limit }

    public mutating func add(_ entry: String) {
        entries.append(entry)
        if entries.count > limit { entries.removeFirst(entries.count - limit) }
    }

    public var rendered: String {
        entries.isEmpty ? "（まだありません）" : entries.enumerated().map { "\($0.offset + 1). \($0.element)" }.joined(separator: "\n")
    }
}
