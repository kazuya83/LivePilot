using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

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

    private sealed class ToolResult
    {
        public required string Id { get; init; }
        public string? Toolset { get; init; }
        public bool IsError { get; set; }
        public List<Block> Content { get; } = [];
    }

    private sealed class StepState
    {
        public List<ToolResult> Results { get; } = [];
        public bool Failed { get; set; }
        public bool Acted { get; set; }
        public bool EndsWithImage { get; set; }
        public StringBuilder Text { get; } = new();
    }

    private sealed class PendingTool
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public string? Toolset { get; init; }
        public StringBuilder Json { get; } = new();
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

    private static readonly JsonElement StringType = JsonSerializer.SerializeToElement(new { type = "string" });

    private static readonly BetaToolUnion[] Tools =
    [
        new BetaToolUnion(new BetaComputerToolset20260801()),
        new BetaTool
        {
            Name = "confirm_with_user",
            Description = "取り返しのつかない操作や、外に向けた操作（送信・投稿・購入・削除など）の直前に、ユーザーに確かめる。ユーザーが「進める」を選んだときだけ続ける。",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["question"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "string",
                        description = "これから何をするのかを、ユーザーの言語で 1〜2 文で。",
                    }),
                },
                Required = ["question"],
            },
            EagerInputStreaming = true,
        },
        new BetaTool
        {
            Name = "annotate",
            Description = "画面の上に枠と短いラベルを重ねて、場所を示す。ユーザーには見えるが、あなたに届く画面には写らない。",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["boxes"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                region = new
                                {
                                    type = "array",
                                    items = new { type = "number" },
                                    description = "[x0, y0, x1, y1]。全画面の画像のピクセル。",
                                },
                                label = StringType,
                            },
                            required = new[] { "region" },
                        },
                    }),
                    ["seconds"] = JsonSerializer.SerializeToElement(new { type = "number", description = "出しておく秒数。省くと 6 秒。" }),
                },
                Required = ["boxes"],
            },
            EagerInputStreaming = true,
        },
    ];

    private AnthropicClient CreateClient()
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new PilotException("API キーがまだ入っていません。メニューの「API キーを設定…」から入れてください。");
        }
        return _settings.BaseUrl is { } url
            ? new AnthropicClient { ApiKey = _settings.ApiKey, BaseUrl = url }
            : new AnthropicClient { ApiKey = _settings.ApiKey };
    }

    private MessageCreateParams BuildParams(List<BetaMessageParam> messages)
    {
        var model = _settings.Model;
        var parameters = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 4096,
            System = _settings.SystemPrompt,
            Tools = Tools,
            OutputConfig = new BetaOutputConfig { Effort = _settings.Effort },
            CacheControl = new BetaCacheControlEphemeral(),
            Messages = messages.ToList(),
        };
        // 安全上の理由で断られたとき、別のモデルで続ける（Haiku には無い仕組み）。
        if (_settings.Fallbacks && !model.Contains("haiku"))
        {
            parameters = parameters with { Fallbacks = new Default(), Betas = [AnthropicBeta.ServerSideFallback2026_07_01] };
        }
        if (_settings.FastMode && model == "claude-opus-5-5") parameters = parameters with { Speed = Speed.Fast };
        return parameters;
    }

    private static BetaImageBlockParam Image(byte[] jpeg) => new()
    {
        Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = "image/jpeg" },
    };

    /// <summary>Claude の返事の中身を、次のリクエストに入れる形に直す。</summary>
    private static List<BetaContentBlockParam> Echo(BetaMessage message)
    {
        var content = new List<BetaContentBlockParam>();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out var text))
            {
                content.Add(new BetaTextBlockParam { Text = text.Text });
            }
            else if (block.TryPickThinking(out var thinking))
            {
                content.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
            }
            else if (block.TryPickRedactedThinking(out var redacted))
            {
                content.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
            }
            else
            {
                var json = block.Json;
                var type = json.TryGetProperty("type", out var t) ? t.GetString() : null;
                var raw = new Dictionary<string, JsonElement>();
                if (type == "tool_use")
                {
                    foreach (var key in (string[])["type", "id", "name", "input", "toolset_name"])
                    {
                        if (json.TryGetProperty(key, out var value)) raw[key] = value;
                    }
                    content.Add(BetaToolUseBlockParam.FromRawUnchecked(raw));
                }
                else if (type == "fallback")
                {
                    foreach (var property in json.EnumerateObject()) raw[property.Name] = property.Value;
                    content.Add(BetaFallbackBlockParam.FromRawUnchecked(raw));
                }
                else
                {
                    throw new PilotException($"扱えない種類の返事が届きました: {type}");
                }
            }
        }
        return content;
    }

    private async Task ExecuteAsync(Run run)
    {
        var ct = run.Cancel.Token;
        try
        {
            var frame = _host.LatestFrameJpeg()
                ?? throw new PilotException("画面がまだ取り込めていません。");
            var client = CreateClient();
            var prompt = $"これまでの作業の記録:\n{_log.Rendered}\n\nユーザーの指示: {run.Text}";
            var messages = new List<BetaMessageParam>
            {
                new BetaUserMessageParam
                {
                    Content = new List<BetaContentBlockParam> { Image(frame), new BetaTextBlockParam { Text = prompt } },
                },
            };
            var reply = "";
            for (var step = 1; ; step++)
            {
                if (step > _settings.MaxSteps)
                {
                    reply = "手順が多くなりすぎたので、いったん止めました。";
                    break;
                }
                var state = new StepState();
                var stream = client.Beta.Messages.CreateStreaming(BuildParams(messages), ct);
                var message = await Watch(stream, run, state).Aggregate();
                await WaitCommittedAsync(run);
                var text = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
                var stopReason = message.RawData.TryGetValue("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String
                    ? sr.GetString() : null;

                if (stopReason == "refusal")
                {
                    reply = "この依頼には対応できませんでした。";
                    break;
                }
                if (stopReason == "tool_use" && state.Results.Count > 0)
                {
                    messages.Add(new BetaAssistantMessageParam { Content = Echo(message) });
                    if (state.Acted) await _host.WaitForSettleAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    if (!state.EndsWithImage && !state.Failed && _host.LatestFrameJpeg() is { } latest)
                    {
                        // 最後の結果に最新の画面を添える。
                        state.Results[^1].Content.Add(Image(latest));
                    }
                    messages.Add(new BetaUserMessageParam
                    {
                        Content = state.Results.Select(r =>
                        {
                            var result = new BetaToolResultBlockParam { ToolUseID = r.Id, IsError = r.IsError, Content = r.Content };
                            return (BetaContentBlockParam)(r.Toolset is null ? result : result with { ToolsetName = r.Toolset });
                        }).ToList(),
                    });
                    _host.SetStatus(PilotStatus.Thinking);
                    continue;
                }
                if (stopReason == "pause_turn")
                {
                    messages.Add(new BetaAssistantMessageParam { Content = Echo(message) });
                    continue;
                }
                reply = stopReason == "max_tokens" && text.Length == 0 ? "返事が長くなりすぎて途中で切れました。" : text;
                break;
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
                _host.ShowError(Describe(error));
                if (ReferenceEquals(_current, run)) _current = null;
                return;
            }
        }
        catch (Exception)
        {
            // 止めたあとに届いた通信エラーは無視する。
        }
        if (ReferenceEquals(_current, run))
        {
            _current = null;
            RefreshStatus();
        }
    }

    private static string Describe(Exception error) => error switch
    {
        PilotException e => e.Message,
        AnthropicUnauthorizedException => "API キーが正しくありません（401）。メニューの「API キーを設定…」で入れ直してください。",
        AnthropicRateLimitException => "利用の上限に当たりました（429）。少し待ってからもう一度お試しください。",
        AnthropicApiException e => $"Claude API のエラー: {e.Message}",
        HttpRequestException e => $"Claude につながりません: {e.Message}",
        _ => error.Message,
    };

    /// <summary>ストリームを見ながら、操作が 1 つ完成するたびに実行する。イベントはそのまま下流に流す。</summary>
    private async IAsyncEnumerable<BetaRawMessageStreamEvent> Watch(
        IAsyncEnumerable<BetaRawMessageStreamEvent> source, Run run, StepState state)
    {
        var pending = new Dictionary<long, PendingTool>();
        await foreach (var ev in source)
        {
            if (ev.TryPickContentBlockStart(out var start))
            {
                var block = ev.Json.GetProperty("content_block");
                if (block.GetProperty("type").GetString() == "tool_use")
                {
                    pending[start.Index] = new PendingTool
                    {
                        Id = block.GetProperty("id").GetString() ?? "",
                        Name = block.GetProperty("name").GetString() ?? "",
                        Toolset = block.TryGetProperty("toolset_name", out var ts) ? ts.GetString() : null,
                    };
                }
            }
            else if (ev.TryPickContentBlockDelta(out var delta))
            {
                if (delta.Delta.TryPickText(out var text))
                {
                    state.Text.Append(text.Text);
                    var soFar = state.Text.ToString();
                    if (run.Committed && !soFar.StartsWith('[')) _host.SetReply(soFar);
                }
                else if (delta.Delta.TryPickInputJson(out var input) && pending.TryGetValue(delta.Index, out var tool))
                {
                    tool.Json.Append(input.PartialJson);
                }
            }
            else if (ev.TryPickContentBlockStop(out var stop) && pending.Remove(stop.Index, out var done))
            {
                // 先読み中はここで止まり、言い終わりが確かめられたら続きから実行する。
                await WaitCommittedAsync(run);
                _host.SetStatus(PilotStatus.Acting);
                state.Results.Add(await RunToolAsync(done, state, run));
            }
            yield return ev;
        }
    }

    // ---- 操作の実行

    private async Task<ToolResult> RunToolAsync(PendingTool tool, StepState state, Run run)
    {
        var result = new ToolResult { Id = tool.Id, Toolset = tool.Toolset };
        ToolResult Done(string text, bool error = false)
        {
            result.Content.Add(new BetaTextBlockParam { Text = text });
            if (error)
            {
                result.IsError = true;
                state.Failed = true;
            }
            state.EndsWithImage = false;
            return result;
        }
        ToolResult Picture(byte[]? jpeg)
        {
            if (jpeg is null) return Done("画面を取り込めませんでした。", error: true);
            result.Content.Add(Image(jpeg));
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
            var raw = tool.Json.ToString();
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
