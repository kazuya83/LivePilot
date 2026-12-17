using System.Diagnostics;
using LivePilot.Core;

namespace LivePilot.Windows;

/// <summary>共通の頭脳部分に、Windows の部品（画面・マウス・表示）をつなぐ。</summary>
public sealed class WinHost(ScreenFeed screen, InputController input, OverlayForm overlay) : IPilotHost
{
    public FrameMapper? Mapper => screen.Mapper;
    public byte[]? LatestFrameJpeg() => screen.LatestFrameJpeg();
    public Task WaitForSettleAsync(CancellationToken ct) => screen.WaitForSettleAsync(ct);
    public Task<byte[]?> ZoomAsync(double x0, double y0, double x1, double y1) => screen.ZoomAsync(x0, y0, x1, y1);

    public (double X, double Y) Cursor => input.Cursor;
    public Task MoveAsync(double x, double y) => input.MoveAsync(x, y);
    public Task ClickAsync((double X, double Y)? at, MouseButton button, int count, IReadOnlyList<ushort> modifiers) =>
        input.ClickAsync(at, button, count, modifiers);
    public Task DragAsync((double X, double Y) from, (double X, double Y) to, IReadOnlyList<ushort> modifiers) =>
        input.DragAsync(from, to, modifiers);
    public Task MouseDownAsync() => input.MouseDownAsync();
    public Task MouseUpAsync() => input.MouseUpAsync();
    public Task ScrollAsync((double X, double Y)? at, string direction, int amount, IReadOnlyList<ushort> modifiers) =>
        input.ScrollAsync(at, direction, amount, modifiers);
    public Task TypeAsync(string text) => input.TypeAsync(text);
    public Task<bool> KeyAsync(string combo, int repeat) => input.KeyAsync(combo, repeat);
    public Task<bool> HoldKeyAsync(string combo, double seconds) => input.HoldKeyAsync(combo, seconds);

    public void SetStatus(PilotStatus status) => overlay.SetStatus(status);
    public void SetTranscript(string text) => overlay.SetTranscript(text);
    public void SetReply(string text) => overlay.SetReply(text);
    public void ShowError(string text) => overlay.ShowError(text);
    public void Ring(double x, double y) => overlay.Ring(x, y);
    public void Annotate(IReadOnlyList<BoxAnnotation> boxes) => overlay.Annotate(boxes);

    public Task<bool> ConfirmAsync(string question)
    {
        using var owner = new Form { TopMost = true, ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.CenterScreen };
        owner.Show();
        var answer = MessageBox.Show(owner, question, "この操作を進めてよいですか？", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        return Task.FromResult(answer == DialogResult.Yes);
    }

    public void Log(string message) => Windows.Log.Write(message);
}

/// <summary>タスクトレイに常駐する本体。</summary>
public sealed class TrayApp : ApplicationContext
{
    private static readonly (string Id, string Title)[] Models =
    [
        ("claude-opus-5-5", "Claude Opus 5.5（既定）"),
        ("claude-sonnet-5-5", "Claude Sonnet 5.5"),
        ("claude-haiku-5-5", "Claude Haiku 5.5（最速・最安）"),
    ];

    private readonly WinSettings _settings = WinSettings.Load();
    private readonly PilotSettings _pilotSettings = new();
    private readonly OverlayForm _overlay = new();
    private readonly ScreenFeed _screen;
    private readonly InputController _input = new();
    private readonly SpeechListener _speech;
    private readonly Speaker _speaker;
    private readonly PilotAgent _agent;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 50 };
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly ToolStripMenuItem _listenItem = new("聞き取りを始める（Ctrl+Alt+Space）");
    private readonly ToolStripMenuItem _speakItem = new("返事を読み上げる");
    private readonly ToolStripMenuItem _fastItem = new("高速モード（Opus 5.5 のみ・料金 2 倍）");
    private readonly List<ToolStripMenuItem> _modelItems = [];
    private readonly List<ToolStripMenuItem> _backendItems = [];

    private static readonly (string Id, string Title)[] Backends =
    [
        ("Auto", "自動（API キーがあれば API、無ければ Claude Code）"),
        ("ClaudeCode", "Claude Code（ログイン済みの契約プランを使う）"),
        ("Api", "API キー（従量課金）"),
    ];

    public TrayApp()
    {
        _settings.ApplyTo(_pilotSettings);
        _overlay.Show();
        _screen = new ScreenFeed(_settings.MaxLongEdge, _settings.FramesPerSecond);
        _speech = new SpeechListener(_settings.Locale);
        _speaker = new Speaker(_settings.Locale);
        _agent = new PilotAgent(new WinHost(_screen, _input, _overlay), _pilotSettings);

        _speech.Partial += text => _agent.Heard(text, Now);
        _speech.Failed += message => { _agent.Listening = false; _overlay.ShowError(message); RefreshMenu(); };
        _agent.UtteranceEnded += _speech.ResetUtterance;
        _agent.Reply += Speak;
        _speaker.Finished += () => { _speech.ResetUtterance(); _speech.Suspended = false; };
        _input.UserActivity += _agent.OnUserActivity;
        _input.StartMonitoring();
        _overlay.HotKeyPressed += ToggleListening;
        _tick.Tick += (_, _) => _agent.Tick(Now);
        _tick.Start();

        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "LivePilot", Visible = true, ContextMenuStrip = BuildMenu() };
        RefreshMenu();

        // Claude Code が入っていれば、API キーが無くてもそのまま使える。
        if (_pilotSettings.ResolvedBackend == PilotBackendKind.Api && _pilotSettings.ApiKey is null) AskApiKey();
        _agent.Warm();
        _overlay.SetReply($"Ctrl+Alt+Space で聞き取りを始めます。タスクトレイのアイコンからも操作できます。（{ConnectionLabel()}）");
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        _listenItem.Click += (_, _) => ToggleListening();
        menu.Items.Add(_listenItem);
        menu.Items.Add("文字で指示する…", null, (_, _) =>
        {
            if (Prompt.Ask("文字で指示する", "やってほしいことを書いてください。", secret: false) is { } text) _agent.Submit(text);
        });
        menu.Items.Add("実行中の操作を止める（Esc 2 回）", null, (_, _) => _agent.Stop("止めました。"));
        menu.Items.Add(new ToolStripSeparator());
        _speakItem.Click += (_, _) => { _settings.SpeakReplies = !_settings.SpeakReplies; SaveSettings(); };
        menu.Items.Add(_speakItem);
        var models = new ToolStripMenuItem("モデル");
        foreach (var (id, title) in Models)
        {
            var item = new ToolStripMenuItem(title) { Tag = id };
            item.Click += (_, _) => { _settings.Model = id; SaveSettings(); };
            _modelItems.Add(item);
            models.DropDownItems.Add(item);
        }
        menu.Items.Add(models);
        var backends = new ToolStripMenuItem("つなぎ方");
        foreach (var (id, title) in Backends)
        {
            var item = new ToolStripMenuItem(title) { Tag = id };
            item.Click += (_, _) =>
            {
                _settings.Backend = id;
                SaveSettings();
                _overlay.SetReply(ConnectionLabel());
            };
            _backendItems.Add(item);
            backends.DropDownItems.Add(item);
        }
        menu.Items.Add(backends);
        _fastItem.Click += (_, _) => { _settings.FastMode = !_settings.FastMode; SaveSettings(); };
        menu.Items.Add(_fastItem);
        menu.Items.Add("API キーを設定…", null, (_, _) => AskApiKey());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("LivePilot を終了", null, (_, _) => ExitThread());
        return menu;
    }

    private void SaveSettings()
    {
        _settings.Save();
        _settings.ApplyTo(_pilotSettings);
        _agent.Warm();
        RefreshMenu();
    }

    private string ConnectionLabel() => _pilotSettings.ResolvedBackend == PilotBackendKind.ClaudeCode
        ? (ClaudeCodeBackend.FindExecutable(_pilotSettings.ClaudeCodePath) is null
            ? "Claude Code が見つかりません。インストールしてログインするか、API キーを設定してください"
            : "Claude Code のログインでつなぎます")
        : (_pilotSettings.ApiKey is null ? "API キーが未設定です" : "API キーでつなぎます");

    private void RefreshMenu()
    {
        _listenItem.Text = _speech.Running ? "聞き取りを止める（Ctrl+Alt+Space）" : "聞き取りを始める（Ctrl+Alt+Space）";
        _tray.Text = _speech.Running ? "LivePilot（聞き取り中）" : "LivePilot";
        _speakItem.Checked = _settings.SpeakReplies;
        _fastItem.Checked = _settings.FastMode;
        foreach (var item in _modelItems) item.Checked = (string?)item.Tag == _settings.Model;
        foreach (var item in _backendItems) item.Checked = string.Equals((string?)item.Tag, _settings.Backend, StringComparison.OrdinalIgnoreCase);
    }

    private async void ToggleListening()
    {
        try
        {
            if (_speech.Running)
            {
                await _speech.StopAsync();
                _agent.ResetHearing();
                _agent.Listening = false;
                _overlay.SetTranscript("");
            }
            else
            {
                await _speech.StartAsync();
                _agent.Warm();
                _agent.Listening = true;
                _overlay.SetReply("");
            }
        }
        catch (Exception error)
        {
            _overlay.ShowError(error.Message);
        }
        RefreshMenu();
    }

    private void AskApiKey()
    {
        if (Prompt.Ask("Anthropic の API キー", "sk-ant- で始まるキーを入れてください。暗号化してこのパソコンに保存します。", secret: true) is not { } key) return;
        _settings.SetApiKey(key);
        _settings.ApplyTo(_pilotSettings);
        _overlay.SetReply(ConnectionLabel());
    }

    private async void Speak(string text)
    {
        if (!_settings.SpeakReplies) return;
        // 自分の声を指示として拾わないよう、読み上げのあいだは聞き取りを止める。
        _speech.Suspended = true;
        _agent.ResetHearing();
        await _speaker.SpeakAsync(text);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _agent.Shutdown();
            _tray.Visible = false;
            _tray.Dispose();
            _tick.Dispose();
            _input.Dispose();
            _screen.Dispose();
            _speech.Dispose();
            _speaker.Dispose();
            _overlay.Dispose();
        }
        base.Dispose(disposing);
    }
}
