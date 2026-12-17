using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;

namespace LivePilot.Core;

/// <summary>Claude が頼んできた操作 1 つ。RawJson は入力（JSON のはずだが、壊れていることもある）。</summary>
public sealed record ActionCall(string Id, string Name, string? Toolset, string RawJson);

/// <summary>操作 1 つの結果。Claude に返す。</summary>
public sealed class ActionResult
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Toolset { get; init; }
    public bool IsError { get; set; }
    public string? Text { get; set; }
    public byte[]? Image { get; set; }
}

public abstract record TurnEvent
{
    /// <summary>ユーザーに見せる文章の続き。</summary>
    public sealed record TextDelta(string Text) : TurnEvent;
    /// <summary>操作が 1 つ届いた。受け取った側が実行し終えるまで、次は届かない。</summary>
    public sealed record Action(ActionCall Call) : TurnEvent;
}

public enum TurnEnd { Done, Actions, Refusal, MaxTokens }

public sealed record TurnSummary(TurnEnd End, string Text);

/// <summary>指示 1 つぶんの会話。</summary>
public interface IPilotConversation : IAsyncDisposable
{
    Task<TurnSummary> StartAsync(byte[] frame, string prompt, Func<TurnEvent, Task> onEvent, CancellationToken ct);
    Task<TurnSummary> ContinueAsync(IReadOnlyList<ActionResult> results, Func<TurnEvent, Task> onEvent, CancellationToken ct);
}

/// <summary>Claude へのつなぎ方（API キー / Claude Code）。</summary>
public interface IPilotBackend : IDisposable
{
    IPilotConversation Open();
    /// <summary>次の会話をすぐ始められるよう、先に用意しておく。</summary>
    void Warm();
    /// <summary>エラーを、ユーザーに見せる言葉に直す。</summary>
    string Describe(Exception error);
}

// ---------------------------------------------------------------------------------------------
// API キーでつなぐ（公式の Anthropic SDK）
// ---------------------------------------------------------------------------------------------

public sealed class ApiBackend(PilotSettings settings) : IPilotBackend
{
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

    public void Warm() { }

    public void Dispose() { }

    public IPilotConversation Open()
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new PilotException("API キーがまだ入っていません。メニューの「API キーを設定…」から入れるか、Claude Code をインストールしてログインしてください。");
        }
        var client = settings.BaseUrl is { } url
            ? new AnthropicClient { ApiKey = settings.ApiKey, BaseUrl = url }
            : new AnthropicClient { ApiKey = settings.ApiKey };
        return new Conversation(client, settings);
    }

    public string Describe(Exception error) => error switch
    {
        PilotException e => e.Message,
        AnthropicUnauthorizedException => "API キーが正しくありません（401）。メニューの「API キーを設定…」で入れ直してください。",
        AnthropicRateLimitException => "利用の上限に当たりました（429）。少し待ってからもう一度お試しください。",
        AnthropicApiException e => $"Claude API のエラー: {e.Message}",
        HttpRequestException e => $"Claude につながりません: {e.Message}",
        _ => error.Message,
    };

    private sealed class Conversation(AnthropicClient client, PilotSettings settings) : IPilotConversation
    {
        private readonly List<BetaMessageParam> _messages = [];

        private sealed class Pending
        {
            public required string Id { get; init; }
            public required string Name { get; init; }
            public string? Toolset { get; init; }
            public StringBuilder Json { get; } = new();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<TurnSummary> StartAsync(byte[] frame, string prompt, Func<TurnEvent, Task> onEvent, CancellationToken ct)
        {
            _messages.Add(new BetaUserMessageParam
            {
                Content = new List<BetaContentBlockParam> { Image(frame), new BetaTextBlockParam { Text = prompt } },
            });
            return RunAsync(onEvent, ct);
        }

        public Task<TurnSummary> ContinueAsync(IReadOnlyList<ActionResult> results, Func<TurnEvent, Task> onEvent, CancellationToken ct)
        {
            _messages.Add(new BetaUserMessageParam
            {
                Content = results.Select(r =>
                {
                    var content = new List<Block>();
                    if (r.Text != null) content.Add(new BetaTextBlockParam { Text = r.Text });
                    if (r.Image != null) content.Add(Image(r.Image));
                    var result = new BetaToolResultBlockParam { ToolUseID = r.Id, IsError = r.IsError, Content = content };
                    return (BetaContentBlockParam)(r.Toolset is null ? result : result with { ToolsetName = r.Toolset });
                }).ToList(),
            });
            return RunAsync(onEvent, ct);
        }

        private async Task<TurnSummary> RunAsync(Func<TurnEvent, Task> onEvent, CancellationToken ct)
        {
            while (true)
            {
                var stream = client.Beta.Messages.CreateStreaming(BuildParams(), ct);
                var message = await Watch(stream, onEvent).Aggregate();
                var text = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
                var stopReason = message.RawData.TryGetValue("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String
                    ? sr.GetString() : null;
                if (stopReason == "refusal") return new TurnSummary(TurnEnd.Refusal, text);
                _messages.Add(new BetaAssistantMessageParam { Content = Echo(message) });
                switch (stopReason)
                {
                    case "pause_turn": continue;
                    case "tool_use": return new TurnSummary(TurnEnd.Actions, text);
                    case "max_tokens": return new TurnSummary(TurnEnd.MaxTokens, text);
                    default: return new TurnSummary(TurnEnd.Done, text);
                }
            }
        }

        private MessageCreateParams BuildParams()
        {
            var model = settings.Model;
            var parameters = new MessageCreateParams
            {
                Model = model,
                MaxTokens = 4096,
                System = settings.SystemPrompt,
                Tools = Tools,
                OutputConfig = new BetaOutputConfig { Effort = settings.Effort },
                CacheControl = new BetaCacheControlEphemeral(),
                Messages = _messages.ToList(),
            };
            // 安全上の理由で断られたとき、別のモデルで続ける（Haiku には無い仕組み）。
            if (settings.Fallbacks && !model.Contains("haiku"))
            {
                parameters = parameters with { Fallbacks = new Default(), Betas = [AnthropicBeta.ServerSideFallback2026_07_01] };
            }
            if (settings.FastMode && model == "claude-opus-5-5") parameters = parameters with { Speed = Speed.Fast };
            return parameters;
        }

        private static BetaImageBlockParam Image(byte[] jpeg) => new()
        {
            Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(jpeg), MediaType = "image/jpeg" },
        };

        /// <summary>ストリームを見ながら、文章と、完成した操作を知らせる。イベントはそのまま下流に流す。</summary>
        private static async IAsyncEnumerable<BetaRawMessageStreamEvent> Watch(
            IAsyncEnumerable<BetaRawMessageStreamEvent> source, Func<TurnEvent, Task> onEvent)
        {
            var pending = new Dictionary<long, Pending>();
            await foreach (var ev in source)
            {
                if (ev.TryPickContentBlockStart(out var start))
                {
                    var block = ev.Json.GetProperty("content_block");
                    if (block.GetProperty("type").GetString() == "tool_use")
                    {
                        pending[start.Index] = new Pending
                        {
                            Id = block.GetProperty("id").GetString() ?? "",
                            Name = block.GetProperty("name").GetString() ?? "",
                            Toolset = block.TryGetProperty("toolset_name", out var ts) ? ts.GetString() : null,
                        };
                    }
                }
                else if (ev.TryPickContentBlockDelta(out var delta))
                {
                    if (delta.Delta.TryPickText(out var text)) await onEvent(new TurnEvent.TextDelta(text.Text));
                    else if (delta.Delta.TryPickInputJson(out var input) && pending.TryGetValue(delta.Index, out var tool))
                    {
                        tool.Json.Append(input.PartialJson);
                    }
                }
                else if (ev.TryPickContentBlockStop(out var stop) && pending.Remove(stop.Index, out var done))
                {
                    await onEvent(new TurnEvent.Action(new ActionCall(done.Id, done.Name, done.Toolset, done.Json.ToString())));
                }
                yield return ev;
            }
        }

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
    }
}
