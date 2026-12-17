using System.Text;
using System.Text.Json;

namespace LivePilot.Core;

/// <summary>
/// 聞き取った言葉と画面をもとに Claude に頼み、返ってきた操作を実行する。Mac 版の Agent.swift と同じ流れ。
///
/// 速くするための工夫:
/// 1. 話している途中でも、文字起こしが一瞬止まったら Claude に投げ始める（先読み）。
///    言い終わったときに同じ文なら、できあがっている操作をすぐ実行する。違っていたら捨ててやり直す。
/// 2. 画面は取り込み続けているので、いつでも最新のコマを待ち時間なしで添えられる。
/// 3. 返事をストリームで受け、操作が 1 つ届くたびに、残りを待たずに実行する。
/// 4. 操作のあとは画面の変化が収まったところで最新のコマを自動で添える。
///
/// 画面を持つスレッド（UI スレッド）の上だけで呼ぶこと。
/// </summary>
public sealed class PilotAgent
{
    private readonly IPilotHost _host;
    private readonly PilotSettings _settings;
    private readonly ActivityLog _log = new();
    private readonly UtteranceTracker _tracker;
    private Run? _current;
    private IPilotBackend? _backend;
    private string _backendKey = "";
    private bool _confirming;
    private bool _listening;

    /// <summary>発話が 1 つ終わった。次の発話に備えて文字起こしを始め直してもらう。</summary>
    public event Action? UtteranceEnded;
    /// <summary>返事の文章ができた（読み上げに使う）。</summary>
    public event Action<string>? Reply;

    public PilotAgent(IPilotHost host, PilotSettings settings)
    {
        _host = host;
        _settings = settings;
        _tracker = new UtteranceTracker(settings.SpeculateAfter, settings.CommitAfter);
    }

    private sealed class Run(string text, bool committed)
    {
        public string Text { get; } = text;
        public bool Committed { get; set; } = committed;
        public CancellationTokenSource Cancel { get; } = new();
        public List<string> Actions { get; } = [];
        public Task? Task { get; set; }
    }

    private sealed class StepState
    {
        public List<ActionResult> Results { get; } = [];
        public bool Failed { get; set; }
        public bool Acted { get; set; }
        public bool EndsWithImage { get; set; }
        public StringBuilder Text { get; } = new();
    }

    public bool Listening
    {
        get => _listening;
        set { _listening = value; RefreshStatus(); }
    }

    /// <summary>実行中の作業が終わるのを待つ（試験用）。</summary>
    public Task Idle => _current?.Task ?? Task.CompletedTask;

    // ---- 入口

    /// <summary>話している途中の文字起こしが届いた。</summary>
    public void Heard(string text, double now)
    {
        _host.SetTranscript(text);
        if (_current is null || !_current.Committed) _host.SetStatus(PilotStatus.Hearing);
        Handle(_tracker.Partial(text, now));
    }

    /// <summary>定期的に（0.05 秒ごとくらいに）呼ぶ。</summary>
    public void Tick(double now) => Handle(_tracker.Tick(now));

    /// <summary>キーボードで打った指示。</summary>
    public void Submit(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return;
        _host.SetTranscript(trimmed);
        Commit(trimmed);
    }

    public void Stop(string reason)
    {
        if (_current is not { } run) return;
        CancelRun(run, "止められた");
        _host.SetReply(reason);
        RefreshStatus();
    }

    public void ResetHearing() => _tracker.Reset();

    /// <summary>人が自分でマウスを動かした・Esc を 2 回押した。</summary>
    public void OnUserActivity(UserActivity activity)
    {
        if (_confirming || _current is not { Committed: true }) return;
        Stop(activity == UserActivity.Mouse ? "手動の操作を優先して止めました。" : "Esc 2 回で止めました。");
    }

    // ---- 先読みと確定

    private void Handle(IReadOnlyList<UtteranceEvent> events)
    {
        foreach (var e in events)
        {
            switch (e)
            {
                case UtteranceEvent.Speculate s:
                    // 実行中の作業があるあいだは先読みしない（言い終わってから割り込む）。
                    if (_current is null && !StopWords.IsStopCommand(s.Text)) Start(s.Text, committed: false);
                    break;
                case UtteranceEvent.Revise:
                    if (_current is { Committed: false } speculative) CancelRun(speculative, null);
                    break;
                case UtteranceEvent.Commit c:
                    UtteranceEnded?.Invoke();
                    Commit(c.Text);
                    break;
            }
        }
    }

    private void Commit(string text)
    {
        if (StopWords.IsStopCommand(text))
        {
            if (_current != null) Stop("止めました。"); else RefreshStatus();
            return;
        }
        if (_current is { } run)
        {
            if (!run.Committed && run.Text == text)
            {
                // 先読みが当たった。できあがっている分をそのまま使う。
                run.Committed = true;
                _host.Log($"speculation hit: {text}");
                _host.SetStatus(PilotStatus.Thinking);
                return;
            }
            CancelRun(run, "新しい指示で中断");
        }
        Start(text, committed: true);
    }

    private void Start(string text, bool committed)
    {
        var run = new Run(text, committed);
        _current = run;
        if (committed) _host.SetStatus(PilotStatus.Thinking);
        run.Task = ExecuteAsync(run);
    }

    private void CancelRun(Run run, string? note)
    {
        run.Cancel.Cancel();
        if (run.Committed && note != null)
        {
            _log.Add($"指示「{run.Text}」→ {note}。済んだ操作: {(run.Actions.Count == 0 ? "なし" : string.Join(", ", run.Actions))}");
        }
        if (ReferenceEquals(_current, run)) _current = null;
    }

    private void RefreshStatus()
    {
        if (_current is { Committed: true }) return;
        _host.SetStatus(_listening ? PilotStatus.Listening : PilotStatus.Idle);
    }

    /// <summary>先読みのあいだは、言い終わりが確かめられるまで何も実行しない。</summary>
    private static async Task WaitCommittedAsync(Run run)
    {
        while (!run.Committed) await Task.Delay(15, run.Cancel.Token);
        run.Cancel.Token.ThrowIfCancellationRequested();
    }

    // ---- Claude とのやり取り

    /// <summary>設定（接続方法・モデルなど）が変わっていたら、つなぎ先を作り直す。</summary>
    private IPilotBackend Backend()
    {
        var key = $"{_settings.ResolvedBackend}|{_settings.Model}|{_settings.Effort}|{_settings.ClaudeCodePath}";
        if (_backend is null || key != _backendKey)
        {
            _backend?.Dispose();
            _backend = _settings.ResolvedBackend == PilotBackendKind.ClaudeCode
                ? new ClaudeCodeBackend(_settings, _host.Log)
                : new ApiBackend(_settings);
            _backendKey = key;
        }
        return _backend;
    }

    /// <summary>次の指示にすぐ応えられるよう、つなぎ先を先に用意しておく。</summary>
    public void Warm()
    {
        try { Backend().Warm(); }
        catch (Exception error) { _host.Log($"warm failed: {error.Message}"); }
    }

    public void Shutdown()
    {
        _current?.Cancel.Cancel();
        _backend?.Dispose();
        _backend = null;
    }

    private async Task ExecuteAsync(Run run)
    {
        var ct = run.Cancel.Token;
        IPilotConversation? conversation = null;
        try
        {
            var frame = _host.LatestFrameJpeg()
                ?? throw new PilotException("画面がまだ取り込めていません。");
            conversation = Backend().Open();
            var size = _host.Mapper is { } m ? $"添えた画面の画像は {m.FrameWidth}x{m.FrameHeight} ピクセルです。\n\n" : "";
            var prompt = $"{size}これまでの作業の記録:\n{_log.Rendered}\n\nユーザーの指示: {run.Text}";
            var state = new StepState();
            async Task OnEvent(TurnEvent e)
            {
                switch (e)
                {
                    case TurnEvent.TextDelta delta:
                        state.Text.Append(delta.Text);
                        var soFar = state.Text.ToString();
                        if (run.Committed && !soFar.TrimStart().StartsWith('[')) _host.SetReply(soFar.Trim());
                        break;
                    case TurnEvent.Action action:
                        // 先読み中はここで止まり、言い終わりが確かめられたら続きから実行する。
                        await WaitCommittedAsync(run);
                        _host.SetStatus(PilotStatus.Acting);
                        state.Results.Add(await RunToolAsync(action.Call, state, run));
                        break;
                }
            }

            var reply = "";
            var summary = await conversation.StartAsync(frame, prompt, OnEvent, ct);
            for (var step = 1; ; step++)
            {
                await WaitCommittedAsync(run);
                if (summary.End == TurnEnd.Refusal)
                {
                    reply = "この依頼には対応できませんでした。";
                    break;
                }
                if (summary.End != TurnEnd.Actions || state.Results.Count == 0)
                {
                    reply = summary.End == TurnEnd.MaxTokens && summary.Text.Length == 0 ? "返事が長くなりすぎて途中で切れました。" : summary.Text;
                    break;
                }
                if (step >= _settings.MaxSteps)
                {
                    reply = "手順が多くなりすぎたので、いったん止めました。";
                    break;
                }
                if (state.Acted) await _host.WaitForSettleAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!state.EndsWithImage && !state.Failed && _host.LatestFrameJpeg() is { } latest)
                {
                    // 最後の結果に最新の画面を添える。
                    state.Results[^1].Image = latest;
                }
                var results = state.Results;
                state = new StepState();
                _host.SetStatus(PilotStatus.Thinking);
                summary = await conversation.ContinueAsync(results, OnEvent, ct);
            }

            var cleaned = reply.Trim();
            var ignored = cleaned.Length == 0 || cleaned.Contains("[ignore]");
            if (ignored && run.Actions.Count == 0)
            {
                _host.SetReply("");
            }
            else
            {
                _host.SetReply(ignored ? "" : cleaned);
                _log.Add($"指示「{run.Text}」→ 操作: {(run.Actions.Count == 0 ? "なし" : string.Join(", ", run.Actions))}。返事: {(ignored ? "なし" : cleaned)}");
                if (!ignored) Reply?.Invoke(cleaned);
            }
            _host.Log($"done: {run.Text} | actions={run.Actions.Count} | reply={cleaned}");
        }
        catch (OperationCanceledException)
        {
            // 先読みが外れた、または止められた。
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            _host.Log($"error: {error}");
            if (run.Committed)
            {
                _host.ShowError(Backend().Describe(error));
                if (ReferenceEquals(_current, run)) _current = null;
                return;
            }
        }
        catch (Exception)
        {
            // 止めたあとに届いた通信エラーは無視する。
        }
        finally
        {
            if (conversation != null) await conversation.DisposeAsync();
        }
        if (ReferenceEquals(_current, run))
        {
            _current = null;
            RefreshStatus();
        }
    }

    // ---- 操作の実行

    private async Task<ActionResult> RunToolAsync(ActionCall tool, StepState state, Run run)
    {
        var result = new ActionResult { Id = tool.Id, Name = tool.Name, Toolset = tool.Toolset };
        ActionResult Done(string text, bool error = false)
        {
            result.Text = text;
            if (error)
            {
                result.IsError = true;
                state.Failed = true;
            }
            state.EndsWithImage = false;
            return result;
        }
        ActionResult Picture(byte[]? jpeg)
        {
            if (jpeg is null) return Done("画面を取り込めませんでした。", error: true);
            result.Image = jpeg;
            state.EndsWithImage = true;
            return result;
        }
        void Acted(string summary)
        {
            state.Acted = true;
            run.Actions.Add(summary);
        }

        if (state.Failed) return Done("Not executed: an earlier computer action in this turn failed.", error: true);
        if (run.Cancel.IsCancellationRequested) return Done("ユーザーが止めました。", error: true);
        if (_host.Mapper is not { } mapper) return Done("画面がまだ取り込めていません。", error: true);

        // 入力はそのまま流れてくるので、JSON として読めるかを自分で確かめる。
        JsonElement args;
        try
        {
            var raw = tool.RawJson;
            args = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw).RootElement;
            if (args.ValueKind != JsonValueKind.Object) throw new JsonException();
        }
        catch (JsonException)
        {
            return Done("INVALID_JSON: 入力が JSON として読めませんでした。もう一度送ってください。", error: true);
        }

        double[]? Numbers(string key, int count)
        {
            if (!args.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Array) return null;
            var numbers = value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).ToArray();
            return numbers.Length == count && value.GetArrayLength() == count ? numbers : null;
        }
        (double X, double Y)? Point(string key) => Numbers(key, 2) is { } p ? mapper.ToScreen(p[0], p[1]) : null;
        string? Text(string key) => args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        double? Number(string key) => args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        var modifiers = KeyMap.ModifierKeys(Text("text"));

        switch (tool.Name)
        {
            case "screenshot":
                if (state.Acted) await _host.WaitForSettleAsync(run.Cancel.Token);
                return Picture(_host.LatestFrameJpeg());

            case "zoom":
            {
                if (Numbers("region", 4) is not { } r) return Done("region は [x0, y0, x1, y1] の数値で指定してください。", error: true);
                if (state.Acted) await _host.WaitForSettleAsync(run.Cancel.Token);
                var a = mapper.ToScreen(Math.Min(r[0], r[2]), Math.Min(r[1], r[3]));
                var b = mapper.ToScreen(Math.Max(r[0], r[2]), Math.Max(r[1], r[3]));
                return Picture(await _host.ZoomAsync(a.X, a.Y, b.X, b.Y));
            }

            case "left_click" or "right_click" or "middle_click" or "double_click" or "triple_click":
            {
                var target = Point("coordinate");
                if (args.TryGetProperty("coordinate", out _) && target is null) return Done("coordinate は [x, y] で指定してください。", error: true);
                var button = tool.Name == "right_click" ? MouseButton.Right : tool.Name == "middle_click" ? MouseButton.Middle : MouseButton.Left;
                var count = tool.Name == "double_click" ? 2 : tool.Name == "triple_click" ? 3 : 1;
                var where = target ?? _host.Cursor;
                _host.Ring(where.X, where.Y);
                await _host.ClickAsync(target, button, count, modifiers);
                Acted(tool.Name);
                return Done("OK");
            }

            case "left_click_drag":
                if (Point("start_coordinate") is not { } from || Point("coordinate") is not { } to)
                {
                    return Done("start_coordinate と coordinate を [x, y] で指定してください。", error: true);
                }
                await _host.DragAsync(from, to, modifiers);
                Acted("drag");
                return Done("OK");

            case "mouse_move":
                if (Point("coordinate") is not { } destination) return Done("coordinate は [x, y] で指定してください。", error: true);
                await _host.MoveAsync(destination.X, destination.Y);
                state.Acted = true;
                return Done("OK");

            case "left_mouse_down":
                await _host.MouseDownAsync();
                Acted(tool.Name);
                return Done("OK");

            case "left_mouse_up":
                await _host.MouseUpAsync();
                Acted(tool.Name);
                return Done("OK");

            case "cursor_position":
            {
                var cursor = _host.Cursor;
                var p = mapper.ToFrame(cursor.X, cursor.Y);
                return Done($"X={p.X}, Y={p.Y}");
            }

            case "scroll":
            {
                var direction = Text("scroll_direction");
                if (direction is not ("up" or "down" or "left" or "right"))
                {
                    return Done("scroll_direction は up / down / left / right のどれかです。", error: true);
                }
                await _host.ScrollAsync(Point("coordinate"), direction, (int)(Number("scroll_amount") ?? 3), modifiers);
                Acted($"scroll {direction}");
                return Done("OK");
            }

            case "type":
            {
                if (Text("text") is not { } typed) return Done("text が必要です。", error: true);
                await _host.TypeAsync(typed);
                Acted($"type「{(typed.Length > 20 ? typed[..20] : typed)}」");
                return Done("OK");
            }

            case "key":
            {
                if (Text("text") is not { } combo) return Done("text が必要です。", error: true);
                if (!await _host.KeyAsync(combo, (int)(Number("repeat") ?? 1)))
                {
                    return Done($"知らないキーです: {combo}。例: Return, Tab, Escape, ctrl+c, ctrl+shift+s, alt+Tab, super, Left, F5", error: true);
                }
                Acted($"key {combo}");
                return Done("OK");
            }

            case "hold_key":
            {
                if (Text("text") is not { } combo || Number("duration") is not { } seconds) return Done("text と duration が必要です。", error: true);
                if (!await _host.HoldKeyAsync(combo, seconds)) return Done($"知らないキーです: {combo}", error: true);
                Acted($"hold {combo}");
                return Done("OK");
            }

            case "wait":
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(Number("duration") ?? 1, 0, 30)), run.Cancel.Token); }
                catch (OperationCanceledException) { return Done("ユーザーが止めました。", error: true); }
                state.Acted = true;
                return Done("OK");

            case "confirm_with_user":
            {
                if (Text("question") is not { Length: > 0 } question) return Done("question が必要です。", error: true);
                _confirming = true;
                bool approved;
                try
                {
                    approved = await _host.ConfirmAsync(question);
                    // 確認の窓を閉じたあと、元のアプリが前に戻るのを待つ。
                    await Task.Delay(400);
                }
                finally
                {
                    _confirming = false;
                }
                run.Actions.Add(approved ? "確認→進める" : "確認→やめる");
                state.Acted = true;
                return Done(approved ? "ユーザーが「進める」を選びました。" : "ユーザーが「やめる」を選びました。この操作はしないでください。");
            }

            case "annotate":
            {
                if (!args.TryGetProperty("boxes", out var boxes) || boxes.ValueKind != JsonValueKind.Array) return Done("boxes が必要です。", error: true);
                var seconds = Math.Clamp(Number("seconds") ?? 6, 1, 60);
                var items = new List<BoxAnnotation>();
                foreach (var box in boxes.EnumerateArray())
                {
                    if (box.ValueKind != JsonValueKind.Object || !box.TryGetProperty("region", out var region) || region.ValueKind != JsonValueKind.Array) continue;
                    var r = region.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).ToArray();
                    if (r.Length != 4) continue;
                    var a = mapper.ToScreen(Math.Min(r[0], r[2]), Math.Min(r[1], r[3]));
                    var b = mapper.ToScreen(Math.Max(r[0], r[2]), Math.Max(r[1], r[3]));
                    var label = box.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                    items.Add(new BoxAnnotation(a.X, a.Y, b.X - a.X, b.Y - a.Y, label, seconds));
                }
                if (items.Count == 0) return Done("region は [x0, y0, x1, y1] で指定してください。", error: true);
                _host.Annotate(items);
                return Done($"OK（{items.Count} 個の枠を出しました）");
            }

            default:
                return Done($"この操作には対応していません: {tool.Name}", error: true);
        }
    }
}

public sealed class PilotException(string message) : Exception(message);
