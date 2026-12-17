import Foundation

/// Claude Code でつなぐとき、返事の文字を少しずつ受け取り、1 行そろうたびに「操作」か「言葉」かを見分ける。
/// 操作は {"action":"left_click","coordinate":[x,y]} のように、1 行に 1 つの JSON で書いてもらう。
/// Windows 版の ClaudeCodeBackend.LineParser と同じ動きにしてある。
public struct ActionLineParser {
    public enum Event: Equatable {
        /// ユーザーに見せる言葉（1 行）。
        case text(String)
        /// 操作。raw は行そのもの（JSON のはずだが、壊れていることもある）。
        case action(id: String, name: String, raw: String)
    }

    private var buffer = ""
    private var count = 0

    public init() {}

    public mutating func feed(_ piece: String) -> [Event] {
        buffer += piece
        var events: [Event] = []
        while let newline = buffer.firstIndex(of: "\n") {
            let line = String(buffer[..<newline])
            buffer.removeSubrange(...newline)
            if let event = classify(line) { events.append(event) }
        }
        return events
    }

    public mutating func flush() -> [Event] {
        let rest = buffer
        buffer = ""
        return classify(rest).map { [$0] } ?? []
    }

    private mutating func classify(_ rawLine: String) -> Event? {
        let line = rawLine.trimmingCharacters(in: .whitespacesAndNewlines)
        if line.isEmpty || line.hasPrefix("```") { return nil }
        guard line.hasPrefix("{") else { return .text(line + "\n") }
        count += 1
        let id = "action_\(count)"
        if let data = line.data(using: .utf8),
           let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let name = object["action"] as? String {
            return .action(id: id, name: name, raw: line)
        }
        return .action(id: id, name: "unknown", raw: line.contains("\"action\"") ? line : "{")
    }
}
