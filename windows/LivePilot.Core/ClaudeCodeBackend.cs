using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LivePilot.Core;

/// <summary>
/// API キーの代わりに、このパソコンに入っている Claude Code（claude コマンド）のログインを使ってつなぐ。
///
/// claude を「ツールなし・会話だけ」で裏で動かし、画面の画像と指示を渡す。
/// 操作は、返事の中に 1 行に 1 つの JSON で書いてもらい、届いた行から順に実行する。
/// 起動の待ち時間を無くすため、次の会話用の claude を 1 つ先に立ち上げておく。
/// </summary>
public sealed class ClaudeCodeBackend(PilotSettings settings, Action<string> log) : IPilotBackend
{
    private Process? _spare;
    private StringBuilder? _spareErrors;
    private bool _disposed;

    /// <summary>API でつなぐときの指示文に足す、操作の書き方の決まり。</summary>
    public const string Protocol = """


        ## 操作の出し方（重要）
        あなたにはツールがありません。操作は、返事の中に 1 行に 1 つの JSON で書きます。アプリがその行を読み取って、上から順に実行します。
        - 1 行で完結した JSON にします。コードブロック（```）では囲みません。
        - ユーザーに伝える言葉は、JSON でないふつうの行に書きます。
        - 操作の行を書いたら、そこで返事を終えてください。次のメッセージで、各操作の結果と最新の画面が届きます。
        - 操作の行が 1 つも無い返事は「作業が終わった」という意味になります。終わったら、何をしたかを 1 文で伝えてください。

        使える操作:
        {"action":"left_click","coordinate":[x,y]}
          right_click / middle_click / double_click / triple_click も同じ形。"text":"ctrl" のように修飾キーを付けられる
        {"action":"left_click_drag","start_coordinate":[x,y],"coordinate":[x,y]}
        {"action":"mouse_move","coordinate":[x,y]}
        {"action":"scroll","coordinate":[x,y],"scroll_direction":"down","scroll_amount":3}
        {"action":"type","text":"入力する文字"}
        {"action":"key","text":"ctrl+s"}
          キーの名前: Return, Tab, Escape, Backspace, Delete, Left, Right, Up, Down, Home, End, PageUp, PageDown, space, F1〜F12。修飾キー: ctrl, alt, shift, super。"repeat":3 で繰り返す
        {"action":"hold_key","text":"shift","duration":1}
        {"action":"wait","duration":1}
        {"action":"zoom","region":[x0,y0,x1,y1]}
          その範囲を拡大した画像が届く
        {"action":"screenshot"}
        {"action":"confirm_with_user","question":"これから何をするのか"}
        {"action":"annotate","boxes":[{"region":[x0,y0,x1,y1],"label":"ラベル"}],"seconds":6}
        """;

    // ---- claude コマンドを探す

    public static string? FindExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        var windows = OperatingSystem.IsWindows();
        string[] names = windows ? ["claude.exe", "claude.cmd", "claude.bat"] : ["claude"];
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        // スタートメニューから起動したアプリには、ターミナルで足した PATH が届いていないことがある。
        folders.Add(Path.Combine(home, ".local", "bin"));
        if (windows)
        {
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
            folders.Add(Path.Combine(home, ".claude", "local"));
        }
        else
        {
            folders.AddRange(["/opt/homebrew/bin", "/usr/local/bin"]);
        }
        foreach (var folder in folders)
        {
            foreach (var name in names)
            {
                try
                {
                    var path = Path.Combine(folder.Trim('"'), name);
                    if (File.Exists(path)) return path;
                }
                catch (ArgumentException)
                {
                    // PATH に変な文字が入っている項目は飛ばす。
                }
            }
        }
        return null;
    }

    // ---- claude を起動する

    private (Process Process, StringBuilder Errors) Spawn()
    {
        var executable = FindExecutable(settings.ClaudeCodePath)
            ?? throw new PilotException("Claude Code（claude コマンド）が見つかりません。Claude Code をインストールしてログインするか、メニューから API キーを設定してください。");
        var folder = Path.Combine(Path.GetTempPath(), "LivePilot");
        Directory.CreateDirectory(folder);
        var promptFile = Path.Combine(folder, "system-prompt.md");
        var prompt = settings.SystemPrompt + Protocol;
        if (!File.Exists(promptFile) || File.ReadAllText(promptFile) != prompt) File.WriteAllText(promptFile, prompt, new UTF8Encoding(false));

        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = folder,
        };
        // npm で入れた Claude Code は .cmd なので、cmd.exe を通して起動する。
        if (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(executable);
        }
        else
        {
            info.FileName = executable;
        }
        string[] arguments =
        [
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--include-partial-messages",
            "--verbose",
            // ファイルを触る・コマンドを動かすといった Claude Code の道具はすべて外す。画面の操作は LivePilot だけが行う。
            "--tools", "",
            "--strict-mcp-config",
            "--setting-sources", "",
            "--disable-slash-commands",
            "--no-session-persistence",
            "--system-prompt-file", promptFile,
            "--model", settings.Model,
            "--effort", settings.Effort,
        ];
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Claude Code の中から起動されたとき用の目印が残っていると、入れ子と見なされるので外す。
        info.Environment.Remove("CLAUDECODE");
        info.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");

        var process = new Process { StartInfo = info };
        var errors = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errors)
            {
                if (errors.Length < 4000) errors.AppendLine(e.Data);
            }
        };
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new PilotException($"Claude Code を起動できませんでした（{executable}）: {error.Message}");
        }
        process.BeginErrorReadLine();
        return (process, errors);
    }

    public void Warm()
    {
        if (_disposed) return;
        lock (this)
        {
            if (_spare is { HasExited: false }) return;
            _spare?.Dispose();
            (_spare, _spareErrors) = Spawn();
        }
    }

    public IPilotConversation Open()
    {
        Process? process;
        StringBuilder? errors;
        lock (this)
        {
            (process, errors) = (_spare, _spareErrors);
            (_spare, _spareErrors) = (null, null);
        }
        if (process is null || process.HasExited)
        {
            process?.Dispose();
            (process, errors) = Spawn();
        }
        // この会話のあとに来る指示のために、次の 1 つを立ち上げておく。
        try { Warm(); }
        catch (Exception error) { log($"claude warm failed: {error.Message}"); }
        return new Conversation(process, errors!);
    }

    public string Describe(Exception error) => error switch
    {
        PilotException e => e.Message,
        IOException => "Claude Code とのやり取りが途中で切れました。もう一度お試しください。",
        _ => error.Message,
    };

    public void Dispose()
    {
        _disposed = true;
        lock (this)
        {
            Kill(_spare);
            _spare = null;
        }
    }

    private static void Kill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // もう終わっていた。
        }
        process.Dispose();
    }

    /// <summary>Claude Code が返したエラーの文章を、次に何をすればよいかが分かる言葉に直す。</summary>
    public static string Explain(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("/login") || lower.Contains("invalid api key") || lower.Contains("not logged in") || lower.Contains("authentication"))
        {
            return "Claude Code にログインしていません。ターミナルで claude を起動してログインしてから、もう一度お試しください。";
        }
        return $"Claude Code からのエラー: {message.Trim()}";
    }

    // ---- 返事の文章から、操作の行を取り出す

    /// <summary>返事の文字を少しずつ受け取り、1 行そろうたびに「操作」か「言葉」かを見分ける。</summary>
    public sealed class LineParser
    {
        private readonly StringBuilder _buffer = new();
        private int _count;

        public IEnumerable<TurnEvent> Feed(string piece)
        {
            _buffer.Append(piece);
            while (true)
            {
                var text = _buffer.ToString();
                var newline = text.IndexOf('\n');
                if (newline < 0) yield break;
                _buffer.Remove(0, newline + 1);
                if (Classify(text[..newline]) is { } e) yield return e;
            }
        }

        public IEnumerable<TurnEvent> Flush()
        {
            var rest = _buffer.ToString();
            _buffer.Clear();
            if (Classify(rest) is { } e) yield return e;
        }

        private TurnEvent? Classify(string rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("```")) return null;
            if (!line.StartsWith('{')) return new TurnEvent.TextDelta(line + "\n");
            var id = $"action_{++_count}";
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String)
                {
                    return new TurnEvent.Action(new ActionCall(id, action.GetString()!, null, line));
                }
            }
            catch (JsonException)
            {
                // 下で「読めなかった操作」として返す。
            }
            return new TurnEvent.Action(new ActionCall(id, "unknown", null, line.Contains("\"action\"") ? line : "{"));
        }
    }

    // ---- 会話 1 つ = claude 1 つ

    private sealed class Conversation(Process process, StringBuilder errors) : IPilotConversation
    {
        public ValueTask DisposeAsync()
        {
            Kill(process);
            return ValueTask.CompletedTask;
        }

        private static object Image(byte[] jpeg) => new
        {
            type = "image",
            source = new { type = "base64", media_type = "image/jpeg", data = Convert.ToBase64String(jpeg) },
        };

        public Task<TurnSummary> StartAsync(byte[] frame, string prompt, Func<TurnEvent, Task> onEvent, CancellationToken ct) =>
            SendAsync([Image(frame), new { type = "text", text = prompt }], onEvent, ct);

        public Task<TurnSummary> ContinueAsync(IReadOnlyList<ActionResult> results, Func<TurnEvent, Task> onEvent, CancellationToken ct)
        {
            var text = new StringBuilder("操作の結果:\n");
            var content = new List<object>();
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                var outcome = r.Text ?? (r.Image != null ? "画像を添えます" : "OK");
                text.AppendLine($"{i + 1}. {r.Name} → {(r.IsError ? "エラー: " : "")}{outcome}");
            }
            var images = results.Where(r => r.Image != null).Select(r => Image(r.Image!)).ToList();
            if (images.Count > 0) text.AppendLine(images.Count == 1 ? "添えた画像が、いまの最新の画面です。" : "画像は結果の順に添えています。最後の画像が、いまの最新の画面です。");
            content.Add(new { type = "text", text = text.ToString() });
            content.AddRange(images);
            return SendAsync(content, onEvent, ct);
        }

        private async Task<TurnSummary> SendAsync(IReadOnlyList<object> content, Func<TurnEvent, Task> onEvent, CancellationToken ct)
        {
            var line = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } });
            await process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);

            var parser = new LineParser();
            var text = new StringBuilder();
            var actions = 0;
            async Task Emit(IEnumerable<TurnEvent> events)
            {
                foreach (var e in events)
                {
                    if (e is TurnEvent.TextDelta delta) text.Append(delta.Text);
                    else actions++;
                    await onEvent(e);
                }
            }

            while (true)
            {
                var output = await process.StandardOutput.ReadLineAsync(ct);
                if (output is null)
                {
                    string detail;
                    lock (errors) detail = errors.ToString().Trim();
                    throw new PilotException(detail.Length > 0 ? Explain(detail) : "Claude Code が途中で終了しました。もう一度お試しください。");
                }
                if (output.Length == 0 || output[0] != '{') continue;
                JsonElement ev;
                try { ev = JsonDocument.Parse(output).RootElement; }
                catch (JsonException) { continue; }
                var type = ev.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "stream_event")
                {
                    if (ev.TryGetProperty("event", out var inner)
                        && inner.TryGetProperty("type", out var innerType) && innerType.GetString() == "content_block_delta"
                        && inner.TryGetProperty("delta", out var delta)
                        && delta.TryGetProperty("type", out var deltaType) && deltaType.GetString() == "text_delta"
                        && delta.TryGetProperty("text", out var piece))
                    {
                        await Emit(parser.Feed(piece.GetString() ?? ""));
                    }
                }
                else if (type == "result")
                {
                    if (ev.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
                    {
                        var message = ev.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()! : "不明なエラー";
                        throw new PilotException(Explain(message));
                    }
                    await Emit(parser.Flush());
                    return new TurnSummary(actions > 0 ? TurnEnd.Actions : TurnEnd.Done, text.ToString().Trim());
                }
            }
        }
    }
}
