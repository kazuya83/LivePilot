namespace LivePilot.Core;

/// <summary>Claude に送るコマの大きさと、画面上の位置（ピクセル）との対応。</summary>
public sealed class FrameMapper
{
    public int FrameWidth { get; }
    public int FrameHeight { get; }
    public double ScreenWidth { get; }
    public double ScreenHeight { get; }

    public FrameMapper(double screenWidth, double screenHeight, int maxLongEdge)
    {
        ScreenWidth = screenWidth;
        ScreenHeight = screenHeight;
        var scale = Math.Min(1.0, maxLongEdge / Math.Max(screenWidth, screenHeight));
        FrameWidth = Math.Max(1, (int)Math.Round(screenWidth * scale, MidpointRounding.AwayFromZero));
        FrameHeight = Math.Max(1, (int)Math.Round(screenHeight * scale, MidpointRounding.AwayFromZero));
    }

    /// <summary>コマの上の位置（左上が原点）を、画面の位置に直す。</summary>
    public (double X, double Y) ToScreen(double x, double y)
    {
        var sx = Math.Clamp(x, 0, FrameWidth) * ScreenWidth / FrameWidth;
        var sy = Math.Clamp(y, 0, FrameHeight) * ScreenHeight / FrameHeight;
        return (Math.Min(sx, ScreenWidth - 1), Math.Min(sy, ScreenHeight - 1));
    }

    public (int X, int Y) ToFrame(double x, double y) =>
        ((int)Math.Round(x * FrameWidth / ScreenWidth, MidpointRounding.AwayFromZero),
         (int)Math.Round(y * FrameHeight / ScreenHeight, MidpointRounding.AwayFromZero));
}

/// <summary>押すキー（Windows の仮想キーコード）と、いっしょに押す修飾キー。</summary>
public sealed record KeyCombo(ushort? KeyCode, IReadOnlyList<ushort> Modifiers)
{
    public bool Equals(KeyCombo? other) =>
        other != null && KeyCode == other.KeyCode && Modifiers.SequenceEqual(other.Modifiers);

    public override int GetHashCode() => HashCode.Combine(KeyCode, Modifiers.Count);
}

/// <summary>"ctrl+shift+s" のような書き方を、Windows の仮想キーコードに直す。</summary>
public static class KeyMap
{
    public const ushort Shift = 0x10, Control = 0x11, Alt = 0x12, Win = 0x5B;

    private static readonly Dictionary<string, ushort> ModifierNames = new()
    {
        ["shift"] = Shift,
        ["ctrl"] = Control, ["control"] = Control,
        ["alt"] = Alt, ["option"] = Alt, ["opt"] = Alt,
        ["win"] = Win, ["super"] = Win, ["meta"] = Win, ["cmd"] = Win, ["command"] = Win, ["windows"] = Win,
    };

    private static readonly Dictionary<string, ushort> Keys = BuildKeys();

    private static Dictionary<string, ushort> BuildKeys()
    {
        var m = new Dictionary<string, ushort>
        {
            ["return"] = 0x0D, ["enter"] = 0x0D, ["kp_enter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20,
            ["backspace"] = 0x08, ["delete"] = 0x2E, ["forwarddelete"] = 0x2E, ["insert"] = 0x2D,
            ["escape"] = 0x1B, ["esc"] = 0x1B,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
            ["arrowleft"] = 0x25, ["arrowup"] = 0x26, ["arrowright"] = 0x27, ["arrowdown"] = 0x28,
            ["home"] = 0x24, ["end"] = 0x23,
            ["pageup"] = 0x21, ["page_up"] = 0x21, ["prior"] = 0x21,
            ["pagedown"] = 0x22, ["page_down"] = 0x22, ["next"] = 0x22,
            ["printscreen"] = 0x2C, ["print"] = 0x2C,
            [";"] = 0xBA, ["semicolon"] = 0xBA, ["="] = 0xBB, ["equal"] = 0xBB, ["plus"] = 0xBB,
            [","] = 0xBC, ["comma"] = 0xBC, ["-"] = 0xBD, ["minus"] = 0xBD,
            ["."] = 0xBE, ["period"] = 0xBE, ["/"] = 0xBF, ["slash"] = 0xBF,
            ["`"] = 0xC0, ["grave"] = 0xC0, ["["] = 0xDB, ["bracketleft"] = 0xDB,
            ["\\"] = 0xDC, ["backslash"] = 0xDC, ["]"] = 0xDD, ["bracketright"] = 0xDD,
            ["'"] = 0xDE, ["apostrophe"] = 0xDE,
        };
        for (var c = 'a'; c <= 'z'; c++) m[c.ToString()] = (ushort)(0x41 + (c - 'a'));
        for (var c = '0'; c <= '9'; c++) m[c.ToString()] = (ushort)(0x30 + (c - '0'));
        for (var i = 1; i <= 12; i++) m[$"f{i}"] = (ushort)(0x70 + i - 1);
        return m;
    }

    public static KeyCombo? Parse(string combo)
    {
        var parts = combo.Trim().Split('+').ToList();
        // "+" そのものを押したいとき（"ctrl++"）も通す。
        if (combo.EndsWith('+') && parts.Count >= 2)
        {
            parts.RemoveRange(parts.Count - 2, 2);
            parts.Add("plus");
        }
        var modifiers = new List<ushort>();
        ushort? key = null;
        foreach (var raw in parts)
        {
            var name = raw.Trim().ToLowerInvariant();
            if (name.Length == 0) return null;
            if (ModifierNames.TryGetValue(name, out var modifier))
            {
                if (!modifiers.Contains(modifier)) modifiers.Add(modifier);
            }
            else if (Keys.TryGetValue(name, out var code))
            {
                if (key != null) return null;
                key = code;
                if (name == "plus" && !modifiers.Contains(Shift)) modifiers.Add(Shift);
            }
            else
            {
                return null;
            }
        }
        if (key == null && modifiers.Count == 0) return null;
        return new KeyCombo(key, modifiers);
    }

    /// <summary>"ctrl+shift" のような修飾キーだけの書き方（クリックやスクロールに付ける）。</summary>
    public static IReadOnlyList<ushort> ModifierKeys(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Split('+')
            .Select(p => ModifierNames.TryGetValue(p.Trim().ToLowerInvariant(), out var v) ? v : (ushort)0)
            .Where(v => v != 0).Distinct().ToList();
    }
}
