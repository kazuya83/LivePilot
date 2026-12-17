import AppKit
import LivePilotCore

/// マウスとキーボードを動かす。あわせて、人が自分で動かしたことを見張る。
final class InputController {
    /// 自分が出した操作に付ける目印。人の操作と見分けるために使う。
    private static let marker: Int64 = 0x4C50_494C
    private let source = CGEventSource(stateID: .hidSystemState)
    private var lastSynthetic = Date.distantPast

    enum UserActivity { case mouse, doubleEscape }
    /// 人がマウスを動かした・Esc を 2 回押したとき。メインスレッドで呼ばれる。
    var onUserActivity: ((UserActivity) -> Void)?

    private var monitor: Any?
    private var movedDistance: CGFloat = 0
    private var lastUserMove = Date.distantPast
    private var lastEscape = Date.distantPast

    static func hasAccessibility(prompt: Bool) -> Bool {
        AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": prompt] as CFDictionary)
    }

    // MARK: 見張り

    func startMonitoring() {
        guard monitor == nil else { return }
        monitor = NSEvent.addGlobalMonitorForEvents(matching: [.mouseMoved, .keyDown]) { [weak self] event in
            self?.observe(event)
        }
    }

    private func observe(_ event: NSEvent) {
        let marked = event.cgEvent?.getIntegerValueField(.eventSourceUserData) == Self.marker
        if marked || Date().timeIntervalSince(lastSynthetic) < 0.12 { return }
        switch event.type {
        case .mouseMoved:
            if Date().timeIntervalSince(lastUserMove) > 1 { movedDistance = 0 }
            lastUserMove = Date()
            movedDistance += abs(event.deltaX) + abs(event.deltaY)
            if movedDistance > 30 {
                movedDistance = 0
                onUserActivity?(.mouse)
            }
        case .keyDown where event.keyCode == 53:
            if Date().timeIntervalSince(lastEscape) < 0.6 {
                lastEscape = .distantPast
                onUserActivity?(.doubleEscape)
            } else {
                lastEscape = Date()
            }
        default:
            break
        }
    }

    // MARK: 操作

    private func post(_ event: CGEvent?, flags: CGEventFlags = []) {
        guard let event else { return }
        if !flags.isEmpty { event.flags = flags }
        event.setIntegerValueField(.eventSourceUserData, value: Self.marker)
        lastSynthetic = Date()
        event.post(tap: .cghidEventTap)
    }

    private func pause(_ seconds: Double) async {
        try? await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
    }

    var cursor: CGPoint { CGEvent(source: nil)?.location ?? .zero }

    func move(to point: CGPoint) {
        post(CGEvent(mouseEventSource: source, mouseType: .mouseMoved, mouseCursorPosition: point, mouseButton: .left))
    }

    func click(at point: CGPoint?, button: CGMouseButton = .left, count: Int = 1, flags: CGEventFlags = []) async {
        let position = point ?? cursor
        if point != nil {
            move(to: position)
            await pause(0.03)
        }
        let (down, up): (CGEventType, CGEventType) = {
            switch button {
            case .right: return (.rightMouseDown, .rightMouseUp)
            case .center: return (.otherMouseDown, .otherMouseUp)
            default: return (.leftMouseDown, .leftMouseUp)
            }
        }()
        for n in 1...max(1, count) {
            for type in [down, up] {
                let event = CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: position, mouseButton: button)
                event?.setIntegerValueField(.mouseEventClickState, value: Int64(n))
                post(event, flags: flags)
                await pause(0.02)
            }
        }
    }

    func mouseDown() {
        post(CGEvent(mouseEventSource: source, mouseType: .leftMouseDown, mouseCursorPosition: cursor, mouseButton: .left))
    }

    func mouseUp() {
        post(CGEvent(mouseEventSource: source, mouseType: .leftMouseUp, mouseCursorPosition: cursor, mouseButton: .left))
    }

    func drag(from start: CGPoint, to end: CGPoint, flags: CGEventFlags = []) async {
        move(to: start)
        await pause(0.05)
        post(CGEvent(mouseEventSource: source, mouseType: .leftMouseDown, mouseCursorPosition: start, mouseButton: .left), flags: flags)
        await pause(0.08)
        let steps = 12
        for i in 1...steps {
            let t = CGFloat(i) / CGFloat(steps)
            let p = CGPoint(x: start.x + (end.x - start.x) * t, y: start.y + (end.y - start.y) * t)
            post(CGEvent(mouseEventSource: source, mouseType: .leftMouseDragged, mouseCursorPosition: p, mouseButton: .left), flags: flags)
            await pause(0.015)
        }
        await pause(0.05)
        post(CGEvent(mouseEventSource: source, mouseType: .leftMouseUp, mouseCursorPosition: end, mouseButton: .left), flags: flags)
    }

    func scroll(at point: CGPoint?, direction: String, amount: Int, flags: CGEventFlags = []) async {
        if let point {
            move(to: point)
            await pause(0.03)
        }
        let lines = Int32(max(1, amount) * 3)
        var vertical: Int32 = 0, horizontal: Int32 = 0
        switch direction {
        case "up": vertical = lines
        case "down": vertical = -lines
        case "left": horizontal = lines
        default: horizontal = -lines
        }
        post(CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 2, wheel1: vertical, wheel2: horizontal, wheel3: 0),
             flags: flags)
    }

    func type(_ text: String) async {
        var chunk: [UniChar] = []
        func flush() async {
            guard !chunk.isEmpty else { return }
            for down in [true, false] {
                let event = CGEvent(keyboardEventSource: source, virtualKey: 0, keyDown: down)
                event?.keyboardSetUnicodeString(stringLength: chunk.count, unicodeString: chunk)
                post(event)
            }
            chunk.removeAll()
            await pause(0.012)
        }
        for character in text {
            if character == "\n" || character == "\t" {
                await flush()
                await tap(keyCode: character == "\n" ? 36 : 48, flags: [])
                continue
            }
            let units = Array(String(character).utf16)
            if chunk.count + units.count > 16 { await flush() }
            chunk.append(contentsOf: units)
        }
        await flush()
    }

    private func tap(keyCode: UInt16, flags: CGEventFlags) async {
        post(CGEvent(keyboardEventSource: source, virtualKey: keyCode, keyDown: true), flags: flags)
        await pause(0.015)
        post(CGEvent(keyboardEventSource: source, virtualKey: keyCode, keyDown: false), flags: flags)
        await pause(0.015)
    }

    /// 押せたら true。知らないキーの名前なら false。
    func key(_ combo: String, repeatCount: Int = 1) async -> Bool {
        guard let parsed = KeyMap.parse(combo) else { return false }
        let flags = CGEventFlags(rawValue: parsed.flags)
        for _ in 0..<min(max(1, repeatCount), 100) {
            if let code = parsed.keyCode {
                await tap(keyCode: code, flags: flags)
            } else {
                await hold(parsed, seconds: 0.05)
            }
        }
        return true
    }

    func holdKey(_ combo: String, seconds: Double) async -> Bool {
        guard let parsed = KeyMap.parse(combo) else { return false }
        await hold(parsed, seconds: min(max(0, seconds), 30))
        return true
    }

    private func hold(_ combo: KeyCombo, seconds: Double) async {
        let flags = CGEventFlags(rawValue: combo.flags)
        let codes = combo.modifierKeyCodes + (combo.keyCode.map { [$0] } ?? [])
        for code in codes { post(CGEvent(keyboardEventSource: source, virtualKey: code, keyDown: true), flags: flags) }
        await pause(seconds)
        for code in codes.reversed() { post(CGEvent(keyboardEventSource: source, virtualKey: code, keyDown: false)) }
    }
}
