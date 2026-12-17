import Foundation

/// Claude のストリーム（SSE）の 1 行を JSON にする。`data:` で始まる行だけが中身を持つ。
public enum SSE {
    public static func json(fromLine line: String) -> [String: Any]? {
        guard line.hasPrefix("data:") else { return nil }
        let payload = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
        guard let data = payload.data(using: .utf8),
              let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
        else { return nil }
        return object
    }
}

public struct StreamError: Error, LocalizedError {
    public let type: String
    public let message: String
    public var errorDescription: String? { "\(type): \(message)" }
}

/// ストリームのイベントを受け取り、返事の中身（content ブロック）を組み立てる。
/// ブロックは受け取った形のまま持つので、次のリクエストにそのまま送り返せる。
public final class MessageAssembler {
    public enum Update {
        case none
        case textDelta(String)
        /// ブロックが 1 つ完成した。tool_use の入力が JSON として壊れていたら inputValid が false。
        case blockDone(block: [String: Any], inputValid: Bool)
    }

    public private(set) var stopReason: String?
    public private(set) var stopDetails: [String: Any]?
    public private(set) var usage: [String: Any] = [:]

    private var slots: [Int: [String: Any]] = [:]
    private var order: [Int] = []
    private var jsonBuffers: [Int: String] = [:]

    public init() {}

    /// 完成した順（index 順）の content。
    public var content: [[String: Any]] { order.compactMap { slots[$0] } }

    /// text ブロックをつないだもの。
    public var text: String {
        content.compactMap { $0["type"] as? String == "text" ? $0["text"] as? String : nil }.joined()
    }

    public func consume(_ event: [String: Any]) throws -> Update {
        switch event["type"] as? String {
        case "message_start":
            if let message = event["message"] as? [String: Any], let u = message["usage"] as? [String: Any] {
                usage = u
            }
        case "content_block_start":
            guard let index = event["index"] as? Int, let block = event["content_block"] as? [String: Any] else { break }
            slots[index] = block
            order.append(index)
            let type = block["type"] as? String
            if type == "tool_use" || type == "server_tool_use" { jsonBuffers[index] = "" }
        case "content_block_delta":
            guard let index = event["index"] as? Int, let delta = event["delta"] as? [String: Any],
                  var block = slots[index] else { break }
            switch delta["type"] as? String {
            case "text_delta":
                let piece = delta["text"] as? String ?? ""
                block["text"] = (block["text"] as? String ?? "") + piece
                slots[index] = block
                return .textDelta(piece)
            case "input_json_delta":
                jsonBuffers[index, default: ""] += delta["partial_json"] as? String ?? ""
            case "thinking_delta":
                block["thinking"] = (block["thinking"] as? String ?? "") + (delta["thinking"] as? String ?? "")
                slots[index] = block
            case "signature_delta":
                block["signature"] = (block["signature"] as? String ?? "") + (delta["signature"] as? String ?? "")
                slots[index] = block
            default:
                break
            }
        case "content_block_stop":
            guard let index = event["index"] as? Int, var block = slots[index] else { break }
            var valid = true
            if let raw = jsonBuffers.removeValue(forKey: index) {
                if raw.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                    block["input"] = [String: Any]()
                } else if let data = raw.data(using: .utf8),
                          let input = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
                    block["input"] = input
                } else {
                    block["input"] = [String: Any]()
                    valid = false
                }
                slots[index] = block
            }
            return .blockDone(block: block, inputValid: valid)
        case "message_delta":
            if let delta = event["delta"] as? [String: Any] {
                if let reason = delta["stop_reason"] as? String { stopReason = reason }
                if let details = delta["stop_details"] as? [String: Any] { stopDetails = details }
            }
            if let u = event["usage"] as? [String: Any] { usage.merge(u) { _, new in new } }
        case "error":
            let error = event["error"] as? [String: Any] ?? [:]
            throw StreamError(type: error["type"] as? String ?? "error",
                              message: error["message"] as? String ?? "不明なエラー")
        default:
            break
        }
        return .none
    }
}
