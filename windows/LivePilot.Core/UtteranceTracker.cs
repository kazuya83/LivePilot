namespace LivePilot.Core;

public abstract record UtteranceEvent
{
    public sealed record Speculate(string Text) : UtteranceEvent;
    public sealed record Revise : UtteranceEvent;
    public sealed record Commit(string Text) : UtteranceEvent;
}

/// <summary>
/// 途中経過の文字起こしを見て、「先読みで Claude に投げる」「言い終わったと見なす」を決める。
/// Mac 版の UtteranceTracker.swift と同じ動きにしてある。
/// </summary>
public sealed class UtteranceTracker
{
    public double SpeculateAfter { get; set; }
    public double CommitAfter { get; set; }
    public int MinCharacters { get; set; }

    private string _text = "";
    private double _lastChange;
    private string? _speculated;

    public UtteranceTracker(double speculateAfter = 0.25, double commitAfter = 0.7, int minCharacters = 2)
    {
        SpeculateAfter = speculateAfter;
        CommitAfter = commitAfter;
        MinCharacters = minCharacters;
    }

    public string CurrentText => _text;

    public void Reset()
    {
        _text = "";
        _speculated = null;
    }

    /// <summary>文字起こしの途中経過が届いた。</summary>
    public IReadOnlyList<UtteranceEvent> Partial(string raw, double now)
    {
        var incoming = raw.Trim();
        if (incoming == _text) return [];
        _text = incoming;
        _lastChange = now;
        if (_speculated != null)
        {
            _speculated = null;
            return [new UtteranceEvent.Revise()];
        }
        return [];
    }

    /// <summary>定期的に呼ぶ。</summary>
    public IReadOnlyList<UtteranceEvent> Tick(double now)
    {
        if (_text.Length < MinCharacters) return [];
        var quiet = now - _lastChange;
        if (quiet >= CommitAfter)
        {
            var done = _text;
            Reset();
            return [new UtteranceEvent.Commit(done)];
        }
        if (quiet >= SpeculateAfter && _speculated == null)
        {
            _speculated = _text;
            return [new UtteranceEvent.Speculate(_text)];
        }
        return [];
    }
}

/// <summary>「止めて」のような、Claude に聞くまでもなくその場で止める言葉。</summary>
public static class StopWords
{
    private static readonly string[] Words =
        ["ストップ", "すとっぷ", "止めて", "とめて", "やめて", "中止", "待って", "まって", "stop", "cancel"];

    public static bool IsStopCommand(string text)
    {
        var t = text.ToLowerInvariant().Trim().Trim('。', '、', '.', '!', '！', '?', '？');
        if (t.Length == 0 || t.Length > 10) return false;
        return Words.Any(t.Contains);
    }
}

/// <summary>発話をまたいで Claude に渡す、短い作業の記録。会話そのものは発話ごとに新しく始める。</summary>
public sealed class ActivityLog(int limit = 8)
{
    private readonly List<string> _entries = [];
    public IReadOnlyList<string> Entries => _entries;

    public void Add(string entry)
    {
        _entries.Add(entry);
        if (_entries.Count > limit) _entries.RemoveRange(0, _entries.Count - limit);
    }

    public string Rendered => _entries.Count == 0
        ? "（まだありません）"
        : string.Join("\n", _entries.Select((e, i) => $"{i + 1}. {e}"));
}
