using System.Text.Json;
using LivePilot.Core;
using Xunit;

/// <summary>Claude Code（claude コマンド）でつなぐ部分を確かめる。</summary>
public class ClaudeCodeTests
{
    // ---- 返事の文章から操作の行を取り出す

    private static List<TurnEvent> Parse(params string[] pieces)
    {
        var parser = new ClaudeCodeBackend.LineParser();
        var events = new List<TurnEvent>();
        foreach (var piece in pieces) events.AddRange(parser.Feed(piece));
        events.AddRange(parser.Flush());
        return events;
    }

    [Fact]
    public void ParserSplitsActionsAndWordsEvenWhenChunksCutLines()
    {
        var events = Parse("メモ帳を開き", "ます\n{\"action\":\"key\",", "\"text\":\"super\"}\n", "```json\n{\"action\":\"type\",\"text\":\"a{b}\\nc\"}\n```\n", "{\"action\":\"screenshot\"}");
        Assert.Equal(4, events.Count);
        Assert.Equal("メモ帳を開きます\n", Assert.IsType<TurnEvent.TextDelta>(events[0]).Text);
        var key = Assert.IsType<TurnEvent.Action>(events[1]).Call;
        Assert.Equal(("action_1", "key", (string?)null), (key.Id, key.Name, key.Toolset));
        Assert.Equal("super", JsonDocument.Parse(key.RawJson).RootElement.GetProperty("text").GetString());
        Assert.Equal("type", Assert.IsType<TurnEvent.Action>(events[2]).Call.Name);
        Assert.Equal("screenshot", Assert.IsType<TurnEvent.Action>(events[3]).Call.Name);
    }

    [Fact]
    public void ParserTurnsBrokenActionIntoUnknownAction()
    {
        var events = Parse("{\"action\":\"type\",\"text\":\"abc\n", "{\"note\":1}\n");
        Assert.All(events, e => Assert.Equal("unknown", Assert.IsType<TurnEvent.Action>(e).Call.Name));
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(((TurnEvent.Action)events[0]).Call.RawJson));
    }

    [Fact]
    public void ExplainsLoginErrors()
    {
        Assert.Contains("ログイン", ClaudeCodeBackend.Explain("Invalid API key · Please run /login"));
        Assert.Contains("使用上限", ClaudeCodeBackend.Explain("使用上限に達しました"));
    }

    // ---- 偽の claude コマンドを相手に、指示から操作まで

    /// <summary>標準入力の 1 行ごとに、決めておいた返事を stream-json で返す偽の claude。</summary>
    private const string FakeClaude = """
        #!/usr/bin/env python3
        import json, os, sys
        replies = json.load(open(os.environ["FAKE_REPLIES"]))
        log = open(os.environ["FAKE_LOG"], "a")
        log.write(json.dumps({"argv": sys.argv[1:]}) + "\n"); log.flush()
        print(json.dumps({"type": "system", "subtype": "init"}), flush=True)
        n = 0
        for line in sys.stdin:
            log.write(line); log.flush()
            reply = replies[n] if n < len(replies) else "おわり"
            n += 1
            if reply.startswith("ERROR:"):
                print(json.dumps({"type": "result", "is_error": True, "result": reply[6:]}), flush=True)
                continue
            for i in range(0, len(reply), 7):
                print(json.dumps({"type": "stream_event", "event": {"type": "content_block_delta", "index": 0,
                      "delta": {"type": "text_delta", "text": reply[i:i+7]}}}, ensure_ascii=False), flush=True)
            print(json.dumps({"type": "result", "is_error": False, "result": reply}, ensure_ascii=False), flush=True)
        """;

    private sealed class Fixture : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "livepilot-test-" + Guid.NewGuid().ToString("N"));
        public AgentTests.FakeHost Host { get; } = new();
        public PilotAgent Agent { get; }
        private string LogPath => Path.Combine(_folder, "log.jsonl");

        public Fixture(params string[] replies)
        {
            Directory.CreateDirectory(_folder);
            var script = Path.Combine(_folder, "claude");
            File.WriteAllText(script, FakeClaude);
#pragma warning disable CA1416
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(_folder, "replies.json"), JsonSerializer.Serialize(replies));
            Environment.SetEnvironmentVariable("FAKE_REPLIES", Path.Combine(_folder, "replies.json"));
            Environment.SetEnvironmentVariable("FAKE_LOG", LogPath);
            Agent = new PilotAgent(Host, new PilotSettings { Backend = PilotBackendKind.ClaudeCode, ClaudeCodePath = script });
        }

        /// <summary>偽の claude が受け取ったもの（起動時の引数と、標準入力の各行）。</summary>
        public List<JsonElement> Received() =>
            File.ReadAllLines(LogPath).Where(l => l.Length > 0).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

        public void Dispose()
        {
            Agent.Shutdown();
            try { Directory.Delete(_folder, true); } catch { }
        }
    }

    [Fact]
    public void RunsActionsFromTextAndSendsResultsBack() => AgentTests.Pump.Run(async () =>
    {
        using var f = new Fixture(
            "メモ帳を開きます\n{\"action\":\"key\",\"text\":\"super\"}\n{\"action\":\"left_click\",\"coordinate\":[720,405]}",
            "メモ帳を開きました。");
        string? spoken = null;
        f.Agent.Reply += text => spoken = text;

        f.Agent.Submit("メモ帳を開いて");
        await f.Agent.Idle;

        Assert.Null(f.Host.Error);
        Assert.Equal(["key super x1", "click 960,540 Left x1 mods=0"], f.Host.Actions);
        Assert.Equal("メモ帳を開きました。", f.Host.Reply);
        Assert.Equal("メモ帳を開きました。", spoken);

        var used = f.Received().Where(e => e.TryGetProperty("type", out _)).ToList();
        Assert.Equal(2, used.Count);
        var first = used[0].GetProperty("message").GetProperty("content");
        Assert.Equal("image", first[0].GetProperty("type").GetString());
        Assert.Contains("メモ帳を開いて", first[1].GetProperty("text").GetString());
        Assert.Contains("1440x810", first[1].GetProperty("text").GetString());
        var second = used[1].GetProperty("message").GetProperty("content");
        var report = second[0].GetProperty("text").GetString()!;
        Assert.Contains("1. key → OK", report);
        Assert.Contains("2. left_click → OK", report);
        Assert.Equal("image", second[1].GetProperty("type").GetString());   // 最新の画面
        Assert.Equal(2, second.GetArrayLength());

        // 起動時に、Claude Code の道具を外し、指示文をファイルで渡している。
        var argv = f.Received().First(e => e.TryGetProperty("argv", out _)).GetProperty("argv").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Equal("", argv[argv.IndexOf("--tools") + 1]);
        Assert.Equal("claude-opus-5-5", argv[argv.IndexOf("--model") + 1]);
        var promptFile = argv[argv.IndexOf("--system-prompt-file") + 1]!;
        Assert.Contains("操作の出し方", File.ReadAllText(promptFile));
    });

    [Fact]
    public void SpeculationHoldsActionsUntilConfirmed() => AgentTests.Pump.Run(async () =>
    {
        using var f = new Fixture("{\"action\":\"key\",\"text\":\"ctrl+t\"}", "新しいタブを開きました。");

        f.Agent.Heard("新しいタブを開いて", 0);
        f.Agent.Tick(0.3);
        await Task.Delay(700);   // 偽の claude が返事を返し終えるのに十分な時間
        Assert.Empty(f.Host.Actions);

        f.Agent.Tick(0.75);
        await f.Agent.Idle;
        Assert.Equal(["key ctrl+t x1"], f.Host.Actions);
        Assert.Equal("新しいタブを開きました。", f.Host.Reply);
    });

    [Fact]
    public void BrokenActionAndLoginErrorAreHandled() => AgentTests.Pump.Run(async () =>
    {
        using (var f = new Fixture("{\"action\":\"type\",\"text\":\"abc", "打ち直しました。"))
        {
            f.Agent.Submit("abc と打って");
            await f.Agent.Idle;
            Assert.Empty(f.Host.Actions);
            var report = f.Received().Last(e => e.TryGetProperty("type", out _)).GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString();
            Assert.Contains("INVALID_JSON", report);
        }
        using (var f = new Fixture("ERROR:Invalid API key · Please run /login"))
        {
            f.Agent.Submit("何かして");
            await f.Agent.Idle;
            Assert.Contains("ログイン", f.Host.Error);
        }
    });

    [Fact]
    public void MissingClaudeIsExplained() => AgentTests.Pump.Run(async () =>
    {
        var host = new AgentTests.FakeHost();
        var agent = new PilotAgent(host, new PilotSettings { Backend = PilotBackendKind.ClaudeCode, ClaudeCodePath = "/no/such/claude" });
        agent.Submit("何かして");
        await agent.Idle;
        Assert.Contains("見つかりません", host.Error);
    });
}
