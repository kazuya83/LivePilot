import AVFoundation
import Speech

/// マイクの音を流し続け、話している途中の文字起こしを次々に返す。
final class SpeechListener: NSObject {
    /// (これまでの文字起こし, 認識側が確定と言ったか)。メインスレッドで呼ばれる。
    var onPartial: ((String, Bool) -> Void)?
    var onError: ((String) -> Void)?

    private let engine = AVAudioEngine()
    private var recognizer: SFSpeechRecognizer?
    private let lock = NSLock()
    private var request: SFSpeechAudioBufferRecognitionRequest?
    private var task: SFSpeechRecognitionTask?
    private var generation = 0
    private(set) var running = false

    /// 読み上げ中など、自分の声を拾わないようにする間は true。
    var suspended = false {
        didSet { if oldValue && !suspended && running { beginTask() } }
    }

    static func requestPermissions() async -> String? {
        let mic = await AVCaptureDevice.requestAccess(for: .audio)
        guard mic else { return "マイクが許可されていません（システム設定 > プライバシーとセキュリティ > マイク）。" }
        let speech = await withCheckedContinuation { (c: CheckedContinuation<SFSpeechRecognizerAuthorizationStatus, Never>) in
            SFSpeechRecognizer.requestAuthorization { c.resume(returning: $0) }
        }
        guard speech == .authorized else {
            return "音声認識が許可されていません（システム設定 > プライバシーとセキュリティ > 音声認識）。"
        }
        return nil
    }

    func start() throws {
        guard !running else { return }
        guard let recognizer = SFSpeechRecognizer(locale: Locale(identifier: Settings.locale)), recognizer.isAvailable else {
            throw ScreenError(message: "音声認識（\(Settings.locale)）が今は使えません。")
        }
        self.recognizer = recognizer
        let input = engine.inputNode
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0 else { throw ScreenError(message: "マイクが見つかりません。") }
        input.removeTap(onBus: 0)
        input.installTap(onBus: 0, bufferSize: 1024, format: format) { [weak self] buffer, _ in
            guard let self, !self.suspended else { return }
            self.lock.lock()
            let request = self.request
            self.lock.unlock()
            request?.append(buffer)
        }
        engine.prepare()
        try engine.start()
        running = true
        beginTask()
        Log.write("listening started onDevice=\(recognizer.supportsOnDeviceRecognition)")
    }

    func stop() {
        guard running else { return }
        running = false
        generation += 1
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
        endTask()
    }

    /// 1 つの発話が終わったら呼ぶ。次の発話をまっさらな文字起こしから始める。
    func restartUtterance() {
        guard running else { return }
        beginTask()
    }

    private func endTask() {
        lock.lock()
        let old = request
        request = nil
        lock.unlock()
        old?.endAudio()
        task?.cancel()
        task = nil
    }

    private func beginTask() {
        endTask()
        guard running, let recognizer else { return }
        generation += 1
        let mine = generation
        let request = SFSpeechAudioBufferRecognitionRequest()
        request.shouldReportPartialResults = true
        request.taskHint = .dictation
        if recognizer.supportsOnDeviceRecognition { request.requiresOnDeviceRecognition = true }
        lock.lock()
        self.request = request
        lock.unlock()
        task = recognizer.recognitionTask(with: request) { [weak self] result, error in
            DispatchQueue.main.async {
                guard let self, mine == self.generation, self.running else { return }
                if let result {
                    self.onPartial?(result.bestTranscription.formattedString, result.isFinal)
                }
                // 無音が続いたときや時間切れのときは認識が終わるので、つなぎ直す。
                if error != nil || result?.isFinal == true {
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.3) {
                        guard mine == self.generation, self.running, !self.suspended else { return }
                        self.beginTask()
                    }
                }
            }
        }
    }
}
