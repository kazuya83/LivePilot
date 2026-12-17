import AppKit

enum PilotStatus {
    case idle, listening, hearing, thinking, acting, error

    var label: String {
        switch self {
        case .idle: return "待機中"
        case .listening: return "聞いています"
        case .hearing: return "聞き取り中（先読みしています）"
        case .thinking: return "考えています"
        case .acting: return "操作しています"
        case .error: return "エラー"
        }
    }

    var color: NSColor {
        switch self {
        case .idle: return .systemGray
        case .listening: return .systemGreen
        case .hearing: return .systemTeal
        case .thinking: return .systemOrange
        case .acting: return .systemBlue
        case .error: return .systemRed
        }
    }
}

struct Annotation {
    let rect: CGRect
    let label: String?
    let expires: Date
}

/// 画面の上に重ねる、クリックを素通しする透明な表示。状態・聞き取った言葉・返事・枠を出す。
/// 画面の取り込みからは外しているので、Claude には見えない。
@MainActor
final class OverlayController {
    private let window: NSPanel
    private let view: OverlayView
    private var timer: Timer?

    init() {
        let frame = NSScreen.main?.frame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
        window = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = false
        window.ignoresMouseEvents = true
        window.level = .screenSaver
        window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        view = OverlayView(frame: NSRect(origin: .zero, size: frame.size))
        window.contentView = view
        window.orderFrontRegardless()
    }

    func setStatus(_ status: PilotStatus) {
        view.status = status
        view.needsDisplay = true
    }

    func setTranscript(_ text: String) {
        view.transcript = text
        view.needsDisplay = true
    }

    func setReply(_ text: String) {
        view.reply = text
        view.needsDisplay = true
    }

    func showError(_ text: String) {
        view.status = .error
        view.reply = text
        view.needsDisplay = true
    }

    /// クリックした場所に輪を出す。
    func ring(at point: CGPoint) {
        view.rings.append((point, Date()))
        animate()
    }

    func annotate(_ items: [Annotation]) {
        view.annotations.append(contentsOf: items)
        animate()
    }

    func clearAnnotations() {
        view.annotations.removeAll()
        view.needsDisplay = true
    }

    private func animate() {
        view.needsDisplay = true
        guard timer == nil else { return }
        timer = Timer.scheduledTimer(withTimeInterval: 1.0 / 30, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                let now = Date()
                self.view.rings.removeAll { now.timeIntervalSince($0.1) > 0.6 }
                self.view.annotations.removeAll { $0.expires < now }
                self.view.needsDisplay = true
                if self.view.rings.isEmpty && self.view.annotations.isEmpty {
                    self.timer?.invalidate()
                    self.timer = nil
                }
            }
        }
    }

    /// 取り返しのつかない操作の前に、人に確かめる。
    func confirm(_ question: String) -> Bool {
        let previous = NSWorkspace.shared.frontmostApplication
        let alert = NSAlert()
        alert.messageText = "この操作を進めてよいですか？"
        alert.informativeText = question
        alert.addButton(withTitle: "進める")
        alert.addButton(withTitle: "やめる")
        alert.window.level = .screenSaver
        NSApp.activate(ignoringOtherApps: true)
        let approved = alert.runModal() == .alertFirstButtonReturn
        previous?.activate()
        return approved
    }
}

final class OverlayView: NSView {
    var status: PilotStatus = .idle
    var transcript = ""
    var reply = ""
    var rings: [(CGPoint, Date)] = []
    var annotations: [Annotation] = []

    override var isFlipped: Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        drawAnnotations()
        drawRings()
        drawPanel()
    }

    private func drawRings() {
        let now = Date()
        for (point, start) in rings {
            let t = CGFloat(min(1, now.timeIntervalSince(start) / 0.6))
            let radius = 8 + 22 * t
            let path = NSBezierPath(ovalIn: CGRect(x: point.x - radius, y: point.y - radius, width: radius * 2, height: radius * 2))
            path.lineWidth = 3
            NSColor.systemBlue.withAlphaComponent(1 - t).setStroke()
            path.stroke()
        }
    }

    private func drawAnnotations() {
        for item in annotations {
            let path = NSBezierPath(roundedRect: item.rect.insetBy(dx: -3, dy: -3), xRadius: 6, yRadius: 6)
            path.lineWidth = 3
            NSColor.systemYellow.withAlphaComponent(0.18).setFill()
            path.fill()
            NSColor.systemYellow.setStroke()
            path.stroke()
            guard let label = item.label, !label.isEmpty else { continue }
            let text = NSAttributedString(string: label, attributes: [
                .font: NSFont.boldSystemFont(ofSize: 14), .foregroundColor: NSColor.black,
            ])
            let size = text.size()
            var origin = CGPoint(x: item.rect.minX, y: item.rect.minY - size.height - 12)
            if origin.y < 4 { origin.y = item.rect.maxY + 6 }
            let box = CGRect(x: origin.x, y: origin.y, width: size.width + 12, height: size.height + 6)
            NSColor.systemYellow.setFill()
            NSBezierPath(roundedRect: box, xRadius: 5, yRadius: 5).fill()
            text.draw(at: CGPoint(x: box.minX + 6, y: box.minY + 3))
        }
    }

    private func drawPanel() {
        let width = min(680, bounds.width - 80)
        let paragraph = NSMutableParagraphStyle()
        paragraph.lineBreakMode = .byWordWrapping
        let content = NSMutableAttributedString(string: "●  ", attributes: [
            .font: NSFont.systemFont(ofSize: 13), .foregroundColor: status.color,
        ])
        content.append(NSAttributedString(string: status.label, attributes: [
            .font: NSFont.boldSystemFont(ofSize: 13), .foregroundColor: NSColor.white,
        ]))
        if !transcript.isEmpty {
            content.append(NSAttributedString(string: "\n「\(transcript)」", attributes: [
                .font: NSFont.systemFont(ofSize: 14), .foregroundColor: NSColor(white: 0.85, alpha: 1),
            ]))
        }
        if !reply.isEmpty {
            content.append(NSAttributedString(string: "\n\(reply)", attributes: [
                .font: NSFont.systemFont(ofSize: 15), .foregroundColor: NSColor.white,
            ]))
        }
        content.addAttribute(.paragraphStyle, value: paragraph, range: NSRange(location: 0, length: content.length))
        let textRect = content.boundingRect(with: CGSize(width: width - 32, height: 400),
                                            options: [.usesLineFragmentOrigin, .usesFontLeading])
        let height = min(400, ceil(textRect.height)) + 22
        let panel = CGRect(x: (bounds.width - width) / 2, y: bounds.height - height - 90, width: width, height: height)
        NSColor(white: 0.08, alpha: 0.86).setFill()
        NSBezierPath(roundedRect: panel, xRadius: 14, yRadius: 14).fill()
        content.draw(with: panel.insetBy(dx: 16, dy: 11), options: [.usesLineFragmentOrigin, .usesFontLeading])
    }
}
