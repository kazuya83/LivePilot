import Foundation
import LivePilotCore

/// API キーの代わりに、この Mac に入っている Claude Code（claude コマンド）のログインを使ってつなぐ。
///
/// claude を「ツールなし・会話だけ」で裏で動かし、画面の画像と指示を渡す。
/// 操作は、返事の中に 1 行に 1 つの JSON で書いてもらい、届いた行から順に実行する。
/// 起動の待ち時間を無くすため、次の会話用の claude を 1 つ先に立ち上げておく。
/// Windows 版の ClaudeCodeBackend.cs と同じ作り。
final class ClaudeCodeSession {
    /// API でつなぐときの指示文に足す、操作の書き方の決まり。
    static let protocolText = """


    ## 操作の出し方（重要）
    あなたにはツールがありません。操作は、返事の中に 1 行に 1 つの JSON で書きます。アプリがその行を読み取って、上から順に実行します。
    - 1 行で完結した JSON にします。コードブロック（```）では囲みません。
    - ユーザーに伝える言葉は、JSON でないふつうの行に書きます。
    - 操作の行を書いたら、そこで返事を終えてください。次のメッセージで、各操作の結果と最新の画面が届きます。
    - 操作の行が 1 つも無い返事は「作業が終わった」という意味になります。終わったら、何をしたかを 1 文で伝えてください。

    使える操作:
    {"action":"left_click","coordinate":[x,y]}
      right_click / middle_click / double_click / triple_click も同じ形。"text":"cmd" のように修飾キーを付けられる
    {"action":"left_click_drag","start_coordinate":[x,y],"coordinate":[x,y]}
    {"action":"mouse_move","coordinate":[x,y]}
    {"action":"scroll","coordinate":[x,y],"scroll_direction":"down","scroll_amount":3}
    {"action":"type","text":"入力する文字"}
    {"action":"key","text":"cmd+s"}
      キーの名前: Return, Tab, Escape, Backspace, Delete, Left, Right, Up, Down, Home, End, PageUp, PageDown, space, F1〜F12。修飾キー: cmd, ctrl, alt, shift。"repeat":3 で繰り返す
    {"action":"hold_key","text":"shift","duration":1}
    {"action":"wait","duration":1}
    {"action":"zoom","region":[x0,y0,x1,y1]}
      その範囲を拡大した画像が届く
    {"action":"screenshot"}
    {"action":"confirm_with_user","question":"これから何をするのか"}
    {"action":"annotate","boxes":[{"region":[x0,y0,x1,y1],"label":"ラベル"}],"seconds":6}
    """

    // MARK: claude コマンドを探す

    private static let extraFolders: [String] = [
        NSHomeDirectory() + "/.local/bin", "/opt/homebrew/bin", "/usr/local/bin", NSHomeDirectory() + "/.claude/local",
    ]

    static func findExecutable() -> String? {
        let manager = FileManager.default
        if let configured = Settings.claudeCodePath { return manager.isExecutableFile(atPath: configured) ? configured : nil }
        // Finder から起動したアプリには、ターミナルで足した PATH が届いていない。
        let path = (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init)
        return (path + extraFolders).map { $0 + "/claude" }.first { manager.isExecutableFile(atPath: $0) }
    }

    // MARK: 先に 1 つ立ち上げておく

    private static var spare: ClaudeCodeSession?
    private static var spareKey = ""
    private static var currentKey: String { "\(Settings.model)|\(Settings.effort)|\(Settings.claudeCodePath ?? "")" }

    /// 次の指示にすぐ応えられるよう、claude を先に起動しておく。
    static func warm() {
        if let existing = spare, existing.process.isRunning, spareKey == currentKey { return }
        spare?.close()
        spare = try? ClaudeCodeSession()
        spareKey = currentKey
    }

    static func take() throws -> ClaudeCodeSession {
        var session = spare
        spare = nil
        if let existing = session, !existing.process.isRunning || spareKey != currentKey {
            existing.close()
            session = nil
        }
        let ready = try session ?? ClaudeCodeSession()
        warm()   // この会話のあとに来る指示のために、次の 1 つを立ち上げておく
        return ready
    }

    static func shutdown() {
        spare?.close()
        spare = nil
    }

    // MARK: 会話 1 つ = claude 1 つ

    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let errors = Pipe()
    private var lines: AsyncLineSequence<FileHandle.AsyncBytes>.AsyncIterator

    private init() throws {
        guard let executable = Self.findExecutable() else {
            throw ScreenError(message: "Claude Code（claude コマンド）が見つかりません。Claude Code をインストールしてログインするか、メニューから API キーを設定してください。")
        }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("LivePilot", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let promptFile = folder.appendingPathComponent("system-prompt.md")
        let prompt = Agent.systemPrompt + Self.protocolText
        if (try? String(contentsOf: promptFile, encoding: .utf8)) != prompt {
            try prompt.write(to: promptFile, atomically: true, encoding: .utf8)
        }

        process.executableURL = URL(fileURLWithPath: executable)
        process.currentDirectoryURL = folder
        process.arguments = [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--include-partial-messages",
            "--verbose",
            // ファイルを触る・コマンドを動かすといった Claude Code の道具はすべて外す。画面の操作は LivePilot だけが行う。
            "--tools", "",
            "--strict-mcp-config",
            "--setting-sources", "",
            "--disable-slash-commands",
            "--no-session-persistence",
            "--system-prompt-file", promptFile.path,
            "--model", Settings.model,
            "--effort", Settings.effort,
        ]
        var environment = ProcessInfo.processInfo.environment
        // Claude Code の中から起動されたとき用の目印が残っていると、入れ子と見なされるので外す。
        environment["CLAUDECODE"] = nil
        environment["CLAUDE_CODE_ENTRYPOINT"] = nil
        // npm で入れた claude は node を探すので、よくある場所を PATH に足しておく。
        environment["PATH"] = ([environment["PATH"] ?? "/usr/bin:/bin"] + Self.extraFolders).joined(separator: ":")
        process.environment = environment
        process.standardInput = input
        process.standardOutput = output
        process.standardError = errors
        lines = output.fileHandleForReading.bytes.lines.makeAsyncIterator()
        do {
            try process.run()
        } catch {
            throw ScreenError(message: "Claude Code を起動できませんでした（\(executable)）: \(error.localizedDescription)")
        }
    }

    func close() {
        if process.isRunning { process.terminate() }
        try? input.fileHandleForWriting.close()
    }

    /// Claude Code が返したエラーの文章を、次に何をすればよいかが分かる言葉に直す。
    static func explain(_ message: String) -> String {
        let lower = message.lowercased()
        if lower.contains("/login") || lower.contains("invalid api key") || lower.contains("not logged in") || lower.contains("authentication") {
            return "Claude Code にログインしていません。ターミナルで claude を起動してログインしてから、もう一度お試しください。"
        }
        return "Claude Code からのエラー: \(message.trimmingCharacters(in: .whitespacesAndNewlines))"
    }

    /// メッセージを 1 つ送り、返事が終わるまで読む。言葉と操作は届くたびに知らせる。
    /// 戻り値は (ユーザー向けの言葉, 操作があったか)。
    func send(
        _ content: [[String: Any]],
        onEvent: @MainActor (ActionLineParser.Event) async throws -> Void
    ) async throws -> (text: String, hadActions: Bool) {
        // 止められたら claude ごと終わらせる（読み取りの待ちもそこで終わる）。
        try await withTaskCancellationHandler {
            try await exchange(content, onEvent: onEvent)
        } onCancel: {
            self.close()
        }
    }

    private func exchange(
        _ content: [[String: Any]],
        onEvent: @MainActor (ActionLineParser.Event) async throws -> Void
    ) async throws -> (text: String, hadActions: Bool) {
        let message: [String: Any] = ["type": "user", "message": ["role": "user", "content": content]]
        var data = try JSONSerialization.data(withJSONObject: message)
        data.append(0x0A)
        try input.fileHandleForWriting.write(contentsOf: data)

        var parser = ActionLineParser()
        var text = ""
        var hadActions = false
        func emit(_ events: [ActionLineParser.Event]) async throws {
            for event in events {
                if case .text(let line) = event { text += line } else { hadActions = true }
                try await onEvent(event)
            }
        }

        while let line = try await lines.next() {
            try Task.checkCancellation()
            guard line.hasPrefix("{"), let lineData = line.data(using: .utf8),
                  let event = try? JSONSerialization.jsonObject(with: lineData) as? [String: Any] else { continue }
            switch event["type"] as? String {
            case "stream_event":
                guard let inner = event["event"] as? [String: Any], inner["type"] as? String == "content_block_delta",
                      let delta = inner["delta"] as? [String: Any], delta["type"] as? String == "text_delta",
                      let piece = delta["text"] as? String else { continue }
                try await emit(parser.feed(piece))
            case "result":
                if event["is_error"] as? Bool == true {
                    throw ScreenError(message: Self.explain(event["result"] as? String ?? "不明なエラー"))
                }
                try await emit(parser.flush())
                return (text.trimmingCharacters(in: .whitespacesAndNewlines), hadActions)
            default:
                continue
            }
        }
        try Task.checkCancellation()
        let detail = String(data: errors.fileHandleForReading.availableData, encoding: .utf8)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        throw ScreenError(message: detail.isEmpty ? "Claude Code が途中で終了しました。もう一度お試しください。" : Self.explain(String(detail.prefix(600))))
    }
}
