using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using LivePilot.Core;
using Xunit;

/// <summary>
/// 偽の画面・偽のマウスと、Claude の代わりをする模擬サーバーで、指示から操作までの流れを確かめる。
/// </summary>
public class AgentTests
{
    // ---- 模擬サーバー（Claude のストリームをまねる）

    private sealed class MockClaude : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Queue<Func<object[]>> _script = new();
        public List<JsonElement> Requests { get; } = [];
        public string Url { get; }
        /// <summary>返事の途中（操作を 1 つ流したあと）で待たせたいときに使う。</summary>
        public TaskCompletionSource? Gate { get; set; }

        public MockClaude()
        {
            var port = 20000 + Random.Shared.Next(20000);
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public void Enqueue(Func<object[]> blocks) => _script.Enqueue(blocks);

        public static object Text(string text) => new { type = "text", text };
        public static object Tool(string id, string name, object input, bool toolset = true) =>
            new { type = "tool_use", id, name, input, toolset };

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Serve(context));
            }
        }

        private async Task Serve(HttpListenerContext context)
        {
            try
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.Clone();
                Func<object[]>? next;
                lock (Requests)
                {
                    Requests.Add(body);
                    _script.TryDequeue(out next);
                }
                var blocks = next?.Invoke() ?? [Text("おわり")];
                context.Response.ContentType = "text/event-stream";
                var output = context.Response.OutputStream;
                async Task Send(object ev)
                {
                    var json = JsonSerializer.Serialize(ev);
                    var type = JsonDocument.Parse(json).RootElement.GetProperty("type").GetString();
                    await output.WriteAsync(Encoding.UTF8.GetBytes($"event: {type}\ndata: {json}\n\n"));
                    await output.FlushAsync();
                }
                await Send(new
                {
                    type = "message_start",
                    message = new
                    {
                        id = "msg_1", type = "message", role = "assistant", model = "claude-opus-5-5",
                        content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null,
                        usage = new { input_tokens = 5, output_tokens = 0 },
                    },
                });
                var anyTool = false;
                for (var i = 0; i < blocks.Length; i++)
                {
                    var block = JsonSerializer.SerializeToElement(blocks[i]);
                    if (block.GetProperty("type").GetString() == "text")
                    {
                        await Send(new { type = "content_block_start", index = i, content_block = new { type = "text", text = "" } });
                        await Send(new { type = "content_block_delta", index = i, delta = new { type = "text_delta", text = block.GetProperty("text").GetString() } });
                    }
                    else
                    {
                        anyTool = true;
                        var start = new Dictionary<string, object?>
                        {
                            ["type"] = "tool_use", ["id"] = block.GetProperty("id").GetString(),
                            ["name"] = block.GetProperty("name").GetString(), ["input"] = new { },
                        };
                        if (block.GetProperty("toolset").GetBoolean()) start["toolset_name"] = "computer";
                        await Send(new { type = "content_block_start", index = i, content_block = start });
                        var input = block.GetProperty("input").ValueKind == JsonValueKind.String
                            ? block.GetProperty("input").GetString()!   // 壊れた JSON をそのまま流す用
                            : block.GetProperty("input").GetRawText();
                        var half = input.Length / 2;
                        await Send(new { type = "content_block_delta", index = i, delta = new { type = "input_json_delta", partial_json = input[..half] } });
                        await Send(new { type = "content_block_delta", index = i, delta = new { type = "input_json_delta", partial_json = input[half..] } });
                    }
                    await Send(new { type = "content_block_stop", index = i });
                    if (Gate is { } gate) await gate.Task;
                }
                await Send(new { type = "message_delta", delta = new { stop_reason = anyTool ? "tool_use" : "end_turn", stop_sequence = (string?)null }, usage = new { output_tokens = 9 } });
                await Send(new { type = "message_stop" });
                output.Close();
            }
            catch
            {
                // 途中で切られたとき（先読みを捨てたとき）はここに来る。
            }
        }

        public void Dispose() => _listener.Stop();
    }

    // ---- 偽の画面とマウス

    internal sealed class FakeHost : IPilotHost
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public List<PilotStatus> Statuses { get; } = [];
        public string Reply { get; private set; } = "";
        public string? Error { get; private set; }
        public bool ConfirmAnswer { get; set; } = true;

        public FrameMapper? Mapper { get; } = new(1920, 1080, 1440);
        public byte[]? LatestFrameJpeg() => [1, 2, 3];
        public Task WaitForSettleAsync(CancellationToken ct) { Calls.Enqueue("settle"); return Task.CompletedTask; }
        public Task<byte[]?> ZoomAsync(double x0, double y0, double x1, double y1)
        {
            Calls.Enqueue($"zoom {x0:0},{y0:0},{x1:0},{y1:0}");
            return Task.FromResult<byte[]?>([9]);
        }

        public (double X, double Y) Cursor => (100, 200);
        public Task MoveAsync(double x, double y) { Calls.Enqueue($"move {x:0},{y:0}"); return Task.CompletedTask; }
        public Task ClickAsync((double X, double Y)? at, MouseButton button, int count, IReadOnlyList<ushort> modifiers)
        {
            Calls.Enqueue($"click {at?.X:0},{at?.Y:0} {button} x{count} mods={modifiers.Count}");
            return Task.CompletedTask;
        }
        public Task DragAsync((double X, double Y) from, (double X, double Y) to, IReadOnlyList<ushort> modifiers)
        {
            Calls.Enqueue($"drag {from.X:0},{from.Y:0}->{to.X:0},{to.Y:0}");
            return Task.CompletedTask;
        }
        public Task MouseDownAsync() { Calls.Enqueue("down"); return Task.CompletedTask; }
        public Task MouseUpAsync() { Calls.Enqueue("up"); return Task.CompletedTask; }
        public Task ScrollAsync((double X, double Y)? at, string direction, int amount, IReadOnlyList<ushort> modifiers)
        {
            Calls.Enqueue($"scroll {direction} {amount}");
            return Task.CompletedTask;
        }
        public Task TypeAsync(string text) { Calls.Enqueue($"type {text}"); return Task.CompletedTask; }
        public Task<bool> KeyAsync(string combo, int repeat)
        {
            Calls.Enqueue($"key {combo} x{repeat}");
            return Task.FromResult(KeyMap.Parse(combo) != null);
        }
        public Task<bool> HoldKeyAsync(string combo, double seconds) => Task.FromResult(KeyMap.Parse(combo) != null);

        public void SetStatus(PilotStatus status) => Statuses.Add(status);
        public void SetTranscript(string text) { }
        public void SetReply(string text) => Reply = text;
        public void ShowError(string text) => Error = text;
        public void Ring(double x, double y) { }
        public void Annotate(IReadOnlyList<BoxAnnotation> boxes) => Calls.Enqueue($"annotate {boxes.Count}");
        public Task<bool> ConfirmAsync(string question) { Calls.Enqueue($"confirm {question}"); return Task.FromResult(ConfirmAnswer); }
        public void Log(string message) { }

        public string[] Actions => Calls.Where(c => c != "settle").ToArray();
    }

    // ---- 画面を持つスレッドの代わり（1 本のスレッドで順番に動かす）

    internal sealed class Pump : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public static void Run(Func<Task> body)
        {
            var previous = Current;
            var pump = new Pump();
            SetSynchronizationContext(pump);
            try
            {
                var task = body();
                task.ContinueWith(_ => pump._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in pump._queue.GetConsumingEnumerable()) callback(state);
                task.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    private static (PilotAgent, FakeHost) Create(MockClaude mock)
    {
        var host = new FakeHost();
        var agent = new PilotAgent(host, new PilotSettings { ApiKey = "sk-ant-api03-test", BaseUrl = mock.Url });
        return (agent, host);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 400; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail($"待っても起きませんでした: {what}");
    }

    private static string Json(JsonElement e) => e.GetRawText();

    // ---- テスト

    [Fact]
    public void RunsActionsThenSendsResultsWithLatestFrame() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [
            MockClaude.Text("開きます"),
            MockClaude.Tool("t1", "key", new { text = "super" }),
            MockClaude.Tool("t2", "left_click", new { coordinate = new[] { 720, 405 } }),
        ]);
        mock.Enqueue(() => [MockClaude.Text("メモ帳を開きました。")]);
        var (agent, host) = Create(mock);
        string? spoken = null;
        agent.Reply += text => spoken = text;

        agent.Submit("メモ帳を開いて");
        await agent.Idle;

        Assert.Null(host.Error);
        Assert.Equal(["key super x1", "click 960,540 Left x1 mods=0"], host.Actions);
        Assert.Equal("メモ帳を開きました。", host.Reply);
        Assert.Equal("メモ帳を開きました。", spoken);
        Assert.Equal(2, mock.Requests.Count);

        var first = mock.Requests[0];
        Assert.Equal("claude-opus-5-5", first.GetProperty("model").GetString());
        Assert.Equal("computer_toolset_20260801", first.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal("default", first.GetProperty("fallbacks").GetString());
        Assert.Equal("low", first.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.True(first.GetProperty("stream").GetBoolean());
        Assert.Equal("image", first.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Contains("メモ帳を開いて", Json(first.GetProperty("messages")[0]));

        // 2 回目: Claude の返事をそのまま返し、操作ごとの結果と最新の画面を付ける。
        var messages = mock.Requests[1].GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        var echoed = messages[1].GetProperty("content");
        Assert.Equal("text", echoed[0].GetProperty("type").GetString());
        Assert.Equal("computer", echoed[1].GetProperty("toolset_name").GetString());
        Assert.Equal("super", echoed[1].GetProperty("input").GetProperty("text").GetString());
        var results = messages[2].GetProperty("content");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("t1", results[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("computer", results[0].GetProperty("toolset_name").GetString());
        Assert.Equal(1, results[0].GetProperty("content").GetArrayLength());
        var last = results[1].GetProperty("content");
        Assert.Equal("text", last[0].GetProperty("type").GetString());
        Assert.Equal("image", last[1].GetProperty("type").GetString());
    });

    [Fact]
    public void SpeculationHoldsActionsUntilTheUtteranceIsConfirmed() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [MockClaude.Tool("t1", "key", new { text = "ctrl+t" })]);
        mock.Enqueue(() => [MockClaude.Text("新しいタブを開きました。")]);
        var (agent, host) = Create(mock);
        var ended = 0;
        agent.UtteranceEnded += () => ended++;

        agent.Heard("新しいタブを開いて", 0);
        agent.Tick(0.3);   // 話の途中だが、文字起こしが止まったので先読みを始める
        await Until(() => mock.Requests.Count == 1, "先読みのリクエスト");
        await Task.Delay(150);
        Assert.Empty(host.Actions);   // まだ言い終わっていないので、何も実行しない

        agent.Tick(0.75);  // 言い終わり。先読みと同じ文なので、そのまま使う
        await agent.Idle;

        Assert.Equal(1, ended);
        Assert.Equal(["key ctrl+t x1"], host.Actions);
        Assert.Equal("新しいタブを開きました。", host.Reply);
        Assert.Equal(2, mock.Requests.Count);   // 言い終わってから投げ直してはいない
    });

    [Fact]
    public void SpeculationIsDroppedWhenSpeechContinues() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [MockClaude.Tool("t1", "key", new { text = "ctrl+w" })]);            // 外れた先読み
        mock.Enqueue(() => [MockClaude.Tool("t2", "type", new { text = "こんにちは" })]);
        mock.Enqueue(() => [MockClaude.Text("入力しました。")]);
        var (agent, host) = Create(mock);

        agent.Heard("閉じて", 0);
        agent.Tick(0.3);
        await Until(() => mock.Requests.Count == 1, "先読みのリクエスト");
        agent.Heard("閉じてじゃなくてこんにちはと入力して", 0.4);   // 続きを話した
        agent.Tick(1.2);
        await agent.Idle;

        Assert.Equal(["type こんにちは"], host.Actions);   // ctrl+w は実行されていない
        Assert.Contains("閉じてじゃなくてこんにちはと入力して", Json(mock.Requests[1].GetProperty("messages")[0]));
    });

    [Fact]
    public void LaterActionsAreSkippedAfterAFailure() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [
            MockClaude.Tool("t1", "key", new { text = "ctrl+nosuchkey" }),
            MockClaude.Tool("t2", "type", new { text = "abc" }),
        ]);
        mock.Enqueue(() => [MockClaude.Text("やり直します。")]);
        var (agent, host) = Create(mock);

        agent.Submit("保存して");
        await agent.Idle;

        Assert.Equal(["key ctrl+nosuchkey x1"], host.Actions);
        var results = mock.Requests[1].GetProperty("messages")[2].GetProperty("content");
        Assert.True(results[0].GetProperty("is_error").GetBoolean());
        Assert.True(results[1].GetProperty("is_error").GetBoolean());
        Assert.Contains("Not executed", Json(results[1]));
        Assert.DoesNotContain("\"image\"", Json(results));
    });

    [Fact]
    public void BrokenToolInputIsReportedNotExecuted() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [MockClaude.Tool("t1", "type", "{\"text\":\"abc")]);
        mock.Enqueue(() => [MockClaude.Text("もう一度送ります。")]);
        var (agent, host) = Create(mock);

        agent.Submit("abc と打って");
        await agent.Idle;

        Assert.Empty(host.Actions);
        Assert.Contains("INVALID_JSON", Json(mock.Requests[1].GetProperty("messages")[2]));
    });

    [Fact]
    public void ConfirmationDenialIsPassedBack() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [MockClaude.Tool("t1", "confirm_with_user", new { question = "メールを送信します。" }, toolset: false)]);
        mock.Enqueue(() => [MockClaude.Text("送信はやめました。")]);
        var (agent, host) = Create(mock);
        host.ConfirmAnswer = false;

        agent.Submit("このメールを送って");
        await agent.Idle;

        Assert.Equal(["confirm メールを送信します。"], host.Actions);
        var result = mock.Requests[1].GetProperty("messages")[2].GetProperty("content")[0];
        Assert.False(result.TryGetProperty("toolset_name", out _));
        Assert.Contains("やめる", Json(result));
        Assert.Equal("送信はやめました。", host.Reply);
    });

    [Fact]
    public void IgnoredSpeechShowsNothing() => Pump.Run(async () =>
    {
        using var mock = new MockClaude();
        mock.Enqueue(() => [MockClaude.Text("[ignore]")]);
        var (agent, host) = Create(mock);
        var replied = false;
        agent.Reply += _ => replied = true;

        agent.Submit("今日は寒いなあ");
        await agent.Idle;

        Assert.Equal("", host.Reply);
        Assert.False(replied);
        Assert.Empty(host.Actions);
    });

    [Fact]
    public void StopWordAndManualMouseCancelTheRun() => Pump.Run(async () =>
    {
        using var mock = new MockClaude { Gate = new TaskCompletionSource() };
        mock.Enqueue(() => [
            MockClaude.Tool("t1", "key", new { text = "ctrl+a" }),
            MockClaude.Tool("t2", "key", new { text = "Delete" }),
        ]);
        var (agent, host) = Create(mock);

        agent.Submit("全部消して");
        await Until(() => host.Actions.Length == 1, "1 つ目の操作");
        agent.OnUserActivity(UserActivity.Mouse);   // 人がマウスを動かした
        mock.Gate.SetResult();
        await Task.Delay(200);

        Assert.Equal(["key ctrl+a x1"], host.Actions);   // Delete は実行されていない
        Assert.Contains("手動", host.Reply);
        Assert.Single(mock.Requests);

        // 「ストップ」は Claude に聞かずにその場で処理する。
        agent.Submit("ストップ");
        await agent.Idle;
        Assert.Single(mock.Requests);
    });

    [Fact]
    public void MissingKeyAndBadKeyAreExplained() => Pump.Run(async () =>
    {
        var host = new FakeHost();
        var agent = new PilotAgent(host, new PilotSettings { ApiKey = null, Backend = PilotBackendKind.Api });
        agent.Submit("何かして");
        await agent.Idle;
        Assert.Contains("API キー", host.Error);
    });
}
