import AppKit
import AVFoundation
import Carbon.HIToolbox

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, AVSpeechSynthesizerDelegate {
    private var statusItem: NSStatusItem!
    private var overlay: OverlayController!
    private let screen = ScreenFeed()
    private let input = InputController()
    private let speech = SpeechListener()
    private let synthesizer = AVSpeechSynthesizer()
    private var agent: Agent!
    private var hotKey: EventHotKeyRef?

    private var listenItem: NSMenuItem!
    private var speakItem: NSMenuItem!
    private var fastItem: NSMenuItem!
    private var modelItems: [NSMenuItem] = []
    private var backendItems: [NSMenuItem] = []

    private static let backends: [(id: Settings.Backend, title: String)] = [
        (.auto, "自動（API キーがあれば API、無ければ Claude Code）"),
        (.claudeCode, "Claude Code（ログイン済みの契約プランを使う）"),
        (.api, "API キー（従量課金）"),
    ]

    private static let models: [(id: String, title: String)] = [
        ("claude-opus-5-5", "Claude Opus 5.5（既定）"),
        ("claude-sonnet-5-5", "Claude Sonnet 5.5"),
        ("claude-haiku-5-5", "Claude Haiku 5.5（最速・最安）"),
    ]

    func applicationDidFinishLaunching(_ notification: Notification) {
        overlay = OverlayController()
        agent = Agent(screen: screen, input: input, overlay: overlay)
        buildMenu()

        // 起動できるかだけを確かめるとき用（許可は求めず、すぐ終わる）。
        if ProcessInfo.processInfo.environment["LIVEPILOT_SMOKE"] == "1" {
            print("LivePilot smoke ok")
            Task { @MainActor in
                try? await Task.sleep(nanoseconds: 1_000_000_000)
                NSApp.terminate(nil)
            }
            return
        }

        synthesizer.delegate = self
        speech.onPartial = { [weak self] text, isFinal in self?.agent.heard(text, isFinal: isFinal) }
        agent.onUtteranceEnded = { [weak self] in self?.speech.restartUtterance() }
        agent.onReply = { [weak self] text in self?.speak(text) }
        screen.onStopped = { [weak self] message in
            Task { @MainActor in self?.overlay.showError("画面の取り込みが止まりました: \(message)") }
        }
        registerHotKey()
        Task { @MainActor in await self.bootstrap() }
    }

    private func bootstrap() async {
        if InputController.hasAccessibility(prompt: true) {
            input.startMonitoring()
        } else {
            overlay.showError("アクセシビリティの許可が必要です（システム設定 > プライバシーとセキュリティ > アクセシビリティ）。許可したら LivePilot を起動し直してください。")
        }
        do {
            try await screen.start()
        } catch {
            overlay.showError("画面を取り込めません。システム設定 > プライバシーとセキュリティ > 画面収録 で LivePilot を許可し、起動し直してください。（\(error.localizedDescription)）")
            return
        }
        guard InputController.hasAccessibility(prompt: false) else { return }
        // Claude Code が入っていれば、API キーが無くてもそのまま使える。
        if Settings.resolvedBackend == .api, Settings.apiKey == nil { askAPIKey() }
        agent.warm()
        overlay.setStatus(.idle)
        overlay.setReply("⌃⌥⌘Space で聞き取りを始めます。メニューバーの ◎ からも操作できます。（\(connectionLabel())）")
    }

    // MARK: メニュー

    private func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.button?.title = "◎"
        let menu = NSMenu()
        listenItem = menu.addItem(withTitle: "聞き取りを始める（⌃⌥⌘Space）", action: #selector(toggleListening), keyEquivalent: "")
        menu.addItem(withTitle: "文字で指示する…", action: #selector(typeInstruction), keyEquivalent: "")
        menu.addItem(withTitle: "実行中の操作を止める（Esc 2 回）", action: #selector(stopRun), keyEquivalent: "")
        menu.addItem(.separator())
        speakItem = menu.addItem(withTitle: "返事を読み上げる", action: #selector(toggleSpeak), keyEquivalent: "")
        let modelMenu = NSMenu()
        for (index, model) in Self.models.enumerated() {
            let item = modelMenu.addItem(withTitle: model.title, action: #selector(chooseModel(_:)), keyEquivalent: "")
            item.tag = index
            modelItems.append(item)
        }
        let modelRoot = menu.addItem(withTitle: "モデル", action: nil, keyEquivalent: "")
        modelRoot.submenu = modelMenu
        let backendMenu = NSMenu()
        for (index, backend) in Self.backends.enumerated() {
            let item = backendMenu.addItem(withTitle: backend.title, action: #selector(chooseBackend(_:)), keyEquivalent: "")
            item.tag = index
            item.target = self
            backendItems.append(item)
        }
        let backendRoot = menu.addItem(withTitle: "つなぎ方", action: nil, keyEquivalent: "")
        backendRoot.submenu = backendMenu
        fastItem = menu.addItem(withTitle: "高速モード（Opus 5.5 のみ・料金 2 倍）", action: #selector(toggleFast), keyEquivalent: "")
        menu.addItem(withTitle: "API キーを設定…", action: #selector(askAPIKey), keyEquivalent: "")
        menu.addItem(.separator())
        menu.addItem(withTitle: "LivePilot を終了", action: #selector(quit), keyEquivalent: "q")
        for item in menu.items + modelMenu.items { item.target = self }
        statusItem.menu = menu
        refreshMenu()
    }

    private func refreshMenu() {
        listenItem.title = speech.running ? "聞き取りを止める（⌃⌥⌘Space）" : "聞き取りを始める（⌃⌥⌘Space）"
        statusItem.button?.title = speech.running ? "◉" : "◎"
        speakItem.state = Settings.speakReplies ? .on : .off
        fastItem.state = Settings.fastMode ? .on : .off
        for item in modelItems { item.state = Self.models[item.tag].id == Settings.model ? .on : .off }
        for item in backendItems { item.state = Self.backends[item.tag].id == Settings.backend ? .on : .off }
    }

    @objc func toggleListening() {
        if speech.running {
            speech.stop()
            agent.resetHearing()
            agent.listening = false
            overlay.setTranscript("")
            refreshMenu()
            return
        }
        Task { @MainActor in
            if let problem = await SpeechListener.requestPermissions() {
                overlay.showError(problem)
                return
            }
            do {
                try speech.start()
                agent.warm()
                agent.listening = true
                overlay.setReply("")
            } catch {
                overlay.showError(error.localizedDescription)
            }
            refreshMenu()
        }
    }

    @objc private func typeInstruction() {
        guard let text = prompt(title: "文字で指示する", message: "やってほしいことを書いてください。", secure: false) else { return }
        agent.submit(text)
    }

    @objc private func stopRun() {
        agent.stop(reason: "止めました。")
    }

    @objc private func toggleSpeak() {
        Settings.speakReplies.toggle()
        refreshMenu()
    }

    @objc private func toggleFast() {
        Settings.fastMode.toggle()
        refreshMenu()
    }

    @objc private func chooseModel(_ sender: NSMenuItem) {
        Settings.model = Self.models[sender.tag].id
        agent.warm()
        refreshMenu()
    }

    @objc private func chooseBackend(_ sender: NSMenuItem) {
        Settings.backend = Self.backends[sender.tag].id
        agent.warm()
        overlay.setReply(connectionLabel())
        refreshMenu()
    }

    private func connectionLabel() -> String {
        if Settings.resolvedBackend == .claudeCode {
            return ClaudeCodeSession.findExecutable() == nil
                ? "Claude Code が見つかりません。インストールしてログインするか、API キーを設定してください"
                : "Claude Code のログインでつなぎます"
        }
        return Settings.apiKey == nil ? "API キーが未設定です" : "API キーでつなぎます"
    }

    @objc private func askAPIKey() {
        guard let key = prompt(title: "Anthropic の API キー",
                               message: "sk-ant- で始まるキーを入れてください。この Mac のキーチェーンに保存します。",
                               secure: true) else { return }
        if !Keychain.save(key.trimmingCharacters(in: .whitespacesAndNewlines)) {
            overlay.showError("API キーをキーチェーンに保存できませんでした。")
        }
    }

    @objc private func quit() {
        ClaudeCodeSession.shutdown()
        NSApp.terminate(nil)
    }

    private func prompt(title: String, message: String, secure: Bool) -> String? {
        let previous = NSWorkspace.shared.frontmostApplication
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        let field: NSTextField = secure ? NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 360, height: 24))
                                        : NSTextField(frame: NSRect(x: 0, y: 0, width: 360, height: 24))
        alert.accessoryView = field
        alert.addButton(withTitle: "OK")
        alert.addButton(withTitle: "キャンセル")
        alert.window.initialFirstResponder = field
        NSApp.activate(ignoringOtherApps: true)
        let ok = alert.runModal() == .alertFirstButtonReturn
        previous?.activate()
        let value = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        return ok && !value.isEmpty ? value : nil
    }

    // MARK: 読み上げ

    private func speak(_ text: String) {
        guard Settings.speakReplies else { return }
        // 自分の声を指示として拾わないよう、読み上げのあいだはマイクを止める。
        speech.suspended = true
        agent.resetHearing()
        let utterance = AVSpeechUtterance(string: text)
        utterance.voice = AVSpeechSynthesisVoice(language: Settings.locale)
        utterance.rate = 0.55
        synthesizer.speak(utterance)
    }

    nonisolated func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didFinish utterance: AVSpeechUtterance) {
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 200_000_000)
            self.speech.suspended = false
        }
    }

    nonisolated func speechSynthesizer(_ synthesizer: AVSpeechSynthesizer, didCancel utterance: AVSpeechUtterance) {
        Task { @MainActor in self.speech.suspended = false }
    }

    // MARK: ショートカット（⌃⌥⌘Space）

    private func registerHotKey() {
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, _, userData in
            guard let userData else { return noErr }
            let delegate = Unmanaged<AppDelegate>.fromOpaque(userData).takeUnretainedValue()
            Task { @MainActor in delegate.toggleListening() }
            return noErr
        }, 1, &spec, Unmanaged.passUnretained(self).toOpaque(), nil)
        let id = EventHotKeyID(signature: OSType(0x4C56_5054), id: 1)
        RegisterEventHotKey(UInt32(kVK_Space), UInt32(controlKey | optionKey | cmdKey), id, GetApplicationEventTarget(), 0, &hotKey)
    }
}

MainActor.assumeIsolated {
    let app = NSApplication.shared
    let delegate = AppDelegate()
    app.delegate = delegate
    app.setActivationPolicy(.accessory)
    app.run()
}
