import AppKit
import CoreImage
import LivePilotCore
import ScreenCaptureKit

struct Frame {
    let base64: String
    let mediaType = "image/jpeg"
}

struct ScreenError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
}

/// 画面を止めずに取り込み続け、いちばん新しいコマをいつでも渡せるようにしておく。
/// 画面が変わったときだけコマが届くので、「変化が収まったか」もここで分かる。
final class ScreenFeed: NSObject, SCStreamOutput, SCStreamDelegate {
    private var stream: SCStream?
    private var filter: SCContentFilter?
    private let queue = DispatchQueue(label: "livepilot.screen")
    private let lock = NSLock()
    private var latest: CVPixelBuffer?
    private var lastChange = Date.distantPast
    private let context = CIContext()
    private let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!

    private(set) var mapper: FrameMapper?
    var onStopped: ((String) -> Void)?

    var isRunning: Bool { stream != nil }

    func start() async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let mainID = CGMainDisplayID()
        guard let display = content.displays.first(where: { $0.displayID == mainID }) ?? content.displays.first else {
            throw ScreenError(message: "取り込める画面が見つかりません。")
        }
        // 自分の表示（状態表示や枠）は Claude に見せない。
        let mine = content.applications.filter { $0.processID == getpid() }
        let filter = SCContentFilter(display: display, excludingApplications: mine, exceptingWindows: [])
        let mapper = FrameMapper(screenWidth: Double(display.width), screenHeight: Double(display.height),
                                 maxLongEdge: Settings.maxLongEdge)

        let config = SCStreamConfiguration()
        config.width = mapper.frameWidth
        config.height = mapper.frameHeight
        config.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(Settings.framesPerSecond))
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.showsCursor = true
        config.queueDepth = 3

        let stream = SCStream(filter: filter, configuration: config, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        try await stream.startCapture()
        self.stream = stream
        self.filter = filter
        self.mapper = mapper
        Log.write("screen feed started \(mapper.frameWidth)x\(mapper.frameHeight) @\(Settings.framesPerSecond)fps")
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid, let buffer = sampleBuffer.imageBuffer else { return }
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false)
            as? [[SCStreamFrameInfo: Any]],
            let raw = attachments.first?[.status] as? Int,
            let status = SCFrameStatus(rawValue: raw), status != .complete {
            return
        }
        lock.lock()
        latest = buffer
        lastChange = Date()
        lock.unlock()
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        self.stream = nil
        Log.write("screen feed stopped: \(error.localizedDescription)")
        onStopped?(error.localizedDescription)
    }

    /// いちばん新しいコマ。取り込みはずっと動いているので、撮り直しの待ち時間は無い。
    func latestFrame() -> Frame? {
        lock.lock()
        let buffer = latest
        lock.unlock()
        guard let buffer else { return nil }
        let image = CIImage(cvPixelBuffer: buffer)
        let options: [CIImageRepresentationOption: Any] = [
            CIImageRepresentationOption(rawValue: kCGImageDestinationLossyCompressionQuality as String): 0.7,
        ]
        guard let data = context.jpegRepresentation(of: image, colorSpace: colorSpace, options: options) else { return nil }
        return Frame(base64: data.base64EncodedString())
    }

    /// 操作のあと、画面の変化が収まるまで待つ。決まった秒数を待つより速く、取りこぼしも少ない。
    func waitForSettle(quiet: TimeInterval = 0.25, minimum: TimeInterval = 0.15, maximum: TimeInterval = 1.2) async {
        let start = Date()
        while true {
            try? await Task.sleep(nanoseconds: 40_000_000)
            if Task.isCancelled { return }
            let elapsed = Date().timeIntervalSince(start)
            if elapsed >= maximum { return }
            let sinceChange = secondsSinceChange()
            if elapsed >= minimum, sinceChange >= quiet { return }
        }
    }

    private func secondsSinceChange() -> TimeInterval {
        lock.lock()
        defer { lock.unlock() }
        return Date().timeIntervalSince(lastChange)
    }

    /// 画面の一部を細かく見たいとき用。コマの上の範囲を、元の解像度で撮り直す。
    func zoom(x0: Double, y0: Double, x1: Double, y1: Double) async -> Frame? {
        guard let filter, let mapper else { return nil }
        let a = mapper.toScreen(x: min(x0, x1), y: min(y0, y1))
        let b = mapper.toScreen(x: max(x0, x1), y: max(y0, y1))
        let rect = CGRect(x: a.x, y: a.y, width: max(8, b.x - a.x), height: max(8, b.y - a.y))
        let scale = min(2.0, Double(Settings.maxLongEdge) / max(rect.width, rect.height))
        let config = SCStreamConfiguration()
        config.sourceRect = rect
        config.width = max(1, Int(rect.width * scale))
        config.height = max(1, Int(rect.height * scale))
        config.showsCursor = false
        guard let image = try? await SCScreenshotManager.captureImage(contentFilter: filter, configuration: config),
              let data = NSBitmapImageRep(cgImage: image).representation(using: .jpeg, properties: [.compressionFactor: 0.8])
        else { return nil }
        return Frame(base64: data.base64EncodedString())
    }
}
