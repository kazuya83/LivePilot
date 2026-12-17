using LivePilot.Core;
using Xunit;

public class CoreTests
{
    [Fact]
    public void SpeculatesThenCommitsSameText()
    {
        var t = new UtteranceTracker(0.25, 0.7);
        Assert.Empty(t.Partial("エッジを", 0));
        Assert.Empty(t.Partial("エッジを開いて", 0.2));
        Assert.Empty(t.Tick(0.3));
        Assert.Equal([new UtteranceEvent.Speculate("エッジを開いて")], t.Tick(0.46));
        Assert.Empty(t.Tick(0.6));
        Assert.Equal([new UtteranceEvent.Commit("エッジを開いて")], t.Tick(0.91));
        Assert.Empty(t.Tick(2.0));
    }

    [Fact]
    public void RevisesWhenSpeechContinues()
    {
        var t = new UtteranceTracker(0.25, 0.7);
        t.Partial("メールを開いて", 0);
        Assert.Equal([new UtteranceEvent.Speculate("メールを開いて")], t.Tick(0.3));
        Assert.Equal([new UtteranceEvent.Revise()], t.Partial("メールを開いて田中さんに", 0.4));
        Assert.Empty(t.Partial("メールを開いて田中さんに返信", 0.5));
        Assert.Equal([new UtteranceEvent.Speculate("メールを開いて田中さんに返信")], t.Tick(0.8));
        Assert.Equal([new UtteranceEvent.Commit("メールを開いて田中さんに返信")], t.Tick(1.25));
    }

    [Fact]
    public void ShortTextIsIgnored()
    {
        var t = new UtteranceTracker();
        t.Partial("あ", 0);
        Assert.Empty(t.Tick(5));
    }

    [Fact]
    public void StopWordsWork()
    {
        Assert.True(StopWords.IsStopCommand("ストップ"));
        Assert.True(StopWords.IsStopCommand("ちょっと止めて！"));
        Assert.True(StopWords.IsStopCommand("Stop."));
        Assert.False(StopWords.IsStopCommand("動画を止めてからメールを開いてください"));
        Assert.False(StopWords.IsStopCommand("エッジを開いて"));
    }

    [Fact]
    public void ActivityLogKeepsRecent()
    {
        var log = new ActivityLog(2);
        log.Add("a"); log.Add("b"); log.Add("c");
        Assert.Equal(["b", "c"], log.Entries);
        Assert.Equal("1. b\n2. c", log.Rendered);
    }

    [Fact]
    public void FrameMapperScales()
    {
        var m = new FrameMapper(1920, 1080, 1440);
        Assert.Equal(1440, m.FrameWidth);
        Assert.Equal(810, m.FrameHeight);
        var p = m.ToScreen(720, 405);
        Assert.Equal(960, p.X, 2);
        Assert.Equal(540, p.Y, 2);
        var edge = m.ToScreen(5000, -3);
        Assert.Equal(1919, edge.X, 2);
        Assert.Equal(0, edge.Y, 2);
        Assert.Equal(1280, new FrameMapper(1280, 800, 1440).FrameWidth);
        Assert.Equal(720, m.ToFrame(960, 540).X);
    }

    [Fact]
    public void KeyMapParses()
    {
        Assert.Equal(new KeyCombo(0x53, [KeyMap.Control, KeyMap.Shift]), KeyMap.Parse("ctrl+shift+s"));
        Assert.Equal((ushort)0x0D, KeyMap.Parse("Return")!.KeyCode);
        Assert.Equal(new KeyCombo(0x52, [KeyMap.Win]), KeyMap.Parse("super+r"));
        Assert.Equal(new KeyCombo(0x09, [KeyMap.Alt]), KeyMap.Parse("alt+Tab"));
        Assert.Equal(new KeyCombo(null, [KeyMap.Shift]), KeyMap.Parse("shift"));
        Assert.Equal((ushort)0xBB, KeyMap.Parse("ctrl++")!.KeyCode);
        Assert.Equal((ushort)0x74, KeyMap.Parse("F5")!.KeyCode);
        Assert.Null(KeyMap.Parse("ctrl+nosuchkey"));
        Assert.Null(KeyMap.Parse("a+b"));
        Assert.Equal([KeyMap.Control, KeyMap.Shift], KeyMap.ModifierKeys("ctrl+shift"));
        Assert.Empty(KeyMap.ModifierKeys(null));
    }
}
