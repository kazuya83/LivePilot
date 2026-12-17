import Foundation

/// Claude に送るコマの大きさと、画面上の位置との対応。
public struct FrameMapper: Equatable {
    public let frameWidth: Int
    public let frameHeight: Int
    public let screenWidth: Double
    public let screenHeight: Double

    public init(screenWidth: Double, screenHeight: Double, maxLongEdge: Int) {
        self.screenWidth = screenWidth
        self.screenHeight = screenHeight
        let scale = min(1.0, Double(maxLongEdge) / max(screenWidth, screenHeight))
        frameWidth = max(1, Int((screenWidth * scale).rounded()))
        frameHeight = max(1, Int((screenHeight * scale).rounded()))
    }

    /// コマの上の位置（左上が原点）を、画面の位置（ポイント）に直す。
    public func toScreen(x: Double, y: Double) -> (x: Double, y: Double) {
        let sx = min(max(x, 0), Double(frameWidth)) * screenWidth / Double(frameWidth)
        let sy = min(max(y, 0), Double(frameHeight)) * screenHeight / Double(frameHeight)
        return (min(sx, screenWidth - 1), min(sy, screenHeight - 1))
    }

    public func toFrame(x: Double, y: Double) -> (x: Int, y: Int) {
        (Int((x * Double(frameWidth) / screenWidth).rounded()), Int((y * Double(frameHeight) / screenHeight).rounded()))
    }
}

/// "cmd+shift+s" のような書き方を、Mac のキーコードと修飾キーに直す。
public struct KeyCombo: Equatable {
    /// 押すキー。修飾キーだけのとき（"shift" など）は nil。
    public let keyCode: UInt16?
    /// CGEventFlags と同じ値。
    public let flags: UInt64
    /// 修飾キーそのもののキーコード（長押しで使う）。
    public let modifierKeyCodes: [UInt16]
}

public enum KeyMap {
    public static let shift: UInt64 = 0x20000
    public static let control: UInt64 = 0x40000
    public static let option: UInt64 = 0x80000
    public static let command: UInt64 = 0x100000

    static let modifiers: [String: (flag: UInt64, code: UInt16)] = [
        "shift": (shift, 56),
        "ctrl": (control, 59), "control": (control, 59),
        "alt": (option, 58), "option": (option, 58), "opt": (option, 58),
        "cmd": (command, 55), "command": (command, 55), "super": (command, 55),
        "meta": (command, 55), "win": (command, 55),
    ]

    static let keys: [String: UInt16] = {
        var m: [String: UInt16] = [
            "a": 0, "s": 1, "d": 2, "f": 3, "h": 4, "g": 5, "z": 6, "x": 7, "c": 8, "v": 9, "b": 11,
            "q": 12, "w": 13, "e": 14, "r": 15, "y": 16, "t": 17, "1": 18, "2": 19, "3": 20, "4": 21,
            "6": 22, "5": 23, "=": 24, "9": 25, "7": 26, "-": 27, "8": 28, "0": 29, "]": 30, "o": 31,
            "u": 32, "[": 33, "i": 34, "p": 35, "l": 37, "j": 38, "'": 39, "k": 40, ";": 41, "\\": 42,
            ",": 43, "/": 44, "n": 45, "m": 46, ".": 47, "`": 50,
            "return": 36, "enter": 36, "kp_enter": 76, "tab": 48, "space": 49,
            "backspace": 51, "delete": 117, "forwarddelete": 117,
            "escape": 53, "esc": 53,
            "left": 123, "right": 124, "down": 125, "up": 126,
            "home": 115, "end": 119, "pageup": 116, "page_up": 116, "prior": 116,
            "pagedown": 121, "page_down": 121, "next": 121,
            "f1": 122, "f2": 120, "f3": 99, "f4": 118, "f5": 96, "f6": 97, "f7": 98, "f8": 100,
            "f9": 101, "f10": 109, "f11": 103, "f12": 111,
            "minus": 27, "equal": 24, "plus": 24, "comma": 43, "period": 47, "slash": 44,
            "semicolon": 41, "backslash": 42, "grave": 50, "apostrophe": 39,
            "bracketleft": 33, "bracketright": 30,
        ]
        for (name, code) in [("arrowleft", 123), ("arrowright", 124), ("arrowdown", 125), ("arrowup", 126)] {
            m[name] = UInt16(code)
        }
        return m
    }()

    public static func parse(_ combo: String) -> KeyCombo? {
        // "+" そのものを押したいとき（"cmd++"）も通す。
        var parts = combo.trimmingCharacters(in: .whitespaces).components(separatedBy: "+")
        if combo.hasSuffix("+"), parts.count >= 2 {
            parts.removeLast(2)
            parts.append("plus")
        }
        var flags: UInt64 = 0
        var modifierCodes: [UInt16] = []
        var keyCode: UInt16?
        for raw in parts {
            let name = raw.trimmingCharacters(in: .whitespaces).lowercased()
            guard !name.isEmpty else { return nil }
            if let modifier = modifiers[name] {
                flags |= modifier.flag
                modifierCodes.append(modifier.code)
            } else if let code = keys[name] {
                guard keyCode == nil else { return nil }
                keyCode = code
                if name == "plus" { flags |= shift }
            } else {
                return nil
            }
        }
        guard keyCode != nil || !modifierCodes.isEmpty else { return nil }
        return KeyCombo(keyCode: keyCode, flags: flags, modifierKeyCodes: modifierCodes)
    }

    /// "ctrl+shift" のような修飾キーだけの書き方（クリックやスクロールに付ける）。
    public static func modifierFlags(_ text: String?) -> UInt64 {
        guard let text, !text.isEmpty else { return 0 }
        return text.components(separatedBy: "+").reduce(0) { acc, raw in
            acc | (modifiers[raw.trimmingCharacters(in: .whitespaces).lowercased()]?.flag ?? 0)
        }
    }
}
