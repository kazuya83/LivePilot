import Foundation
import LivePilotCore

struct APIError: LocalizedError {
    let status: Int
    let message: String

    var errorDescription: String? {
        switch status {
        case 0: return message
        case 401: return "API キーが正しくありません（401）。メニューの「API キーを設定…」で入れ直してください。"
        case 429: return "利用の上限に当たりました（429）。少し待ってからもう一度お試しください。"
        default: return "Claude API のエラー（\(status)）: \(message)"
        }
    }

    /// 少し待てば通るかもしれないもの。
    var retryable: Bool { status == 429 || status >= 500 }
}

/// Claude の Messages API をストリームで呼ぶ。Swift には公式 SDK が無いので HTTP を直接使う。
final class ClaudeClient {
    private let session: URLSession = {
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 120
        return URLSession(configuration: config)
    }()

    func stream(
        body: [String: Any],
        betas: [String],
        onUpdate: @MainActor (MessageAssembler.Update) async throws -> Void
    ) async throws -> MessageAssembler {
        var attempt = 0
        while true {
            do {
                return try await once(body: body, betas: betas, onUpdate: onUpdate)
            } catch let error as APIError where error.retryable && attempt < 1 {
                attempt += 1
                Log.write("retrying after \(error.status)")
                try await Task.sleep(nanoseconds: 1_000_000_000)
            }
        }
    }

    private func once(
        body: [String: Any],
        betas: [String],
        onUpdate: @MainActor (MessageAssembler.Update) async throws -> Void
    ) async throws -> MessageAssembler {
        guard let key = Settings.apiKey else {
            throw APIError(status: 0, message: "API キーがまだ入っていません。メニューの「API キーを設定…」から入れてください。")
        }
        guard let url = URL(string: Settings.baseURL + "/v1/messages" + (betas.isEmpty ? "" : "?beta=true")) else {
            throw APIError(status: 0, message: "接続先の URL が正しくありません。")
        }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "content-type")
        request.setValue(key, forHTTPHeaderField: "x-api-key")
        request.setValue("2023-06-01", forHTTPHeaderField: "anthropic-version")
        if !betas.isEmpty { request.setValue(betas.joined(separator: ","), forHTTPHeaderField: "anthropic-beta") }
        // キーの並びを固定して、キャッシュが毎回同じ前半部分に当たるようにする。
        request.httpBody = try JSONSerialization.data(withJSONObject: body, options: [.sortedKeys])

        let (bytes, response) = try await session.bytes(for: request)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard status == 200 else {
            var data = Data()
            for try await byte in bytes { data.append(byte) }
            let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
            let message = (json?["error"] as? [String: Any])?["message"] as? String
                ?? String(data: data.prefix(400), encoding: .utf8) ?? ""
            Log.write("api error \(status): \(message)")
            throw APIError(status: status, message: message)
        }

        let assembler = MessageAssembler()
        for try await line in bytes.lines {
            guard let event = SSE.json(fromLine: line) else { continue }
            try await onUpdate(try assembler.consume(event))
        }
        return assembler
    }
}
