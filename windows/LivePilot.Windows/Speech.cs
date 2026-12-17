using Windows.Globalization;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechRecognition;
using Windows.Media.SpeechSynthesis;

namespace LivePilot.Windows;

/// <summary>マイクの音を聞き続け、話している途中の文字起こしを次々に返す（Windows の音声認識）。</summary>
public sealed class SpeechListener : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly string _locale;
    private SpeechRecognizer? _recognizer;
    private string _prefix = "";   // この発話のうち、認識側がすでに確定した部分

    /// <summary>これまでの文字起こし。画面を持つスレッドで呼ばれる。</summary>
    public event Action<string>? Partial;
    public event Action<string>? Failed;

    public bool Running { get; private set; }
    /// <summary>読み上げ中など、自分の声を拾わないようにする間は true。</summary>
    public bool Suspended { get; set; }

    public SpeechListener(string locale)
    {
        _locale = locale;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    }

    public async Task StartAsync()
    {
        if (Running) return;
        try
        {
            var recognizer = new SpeechRecognizer(new Language(_locale));
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
            var compiled = await recognizer.CompileConstraintsAsync();
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
            {
                throw new InvalidOperationException($"音声認識の準備に失敗しました（{compiled.Status}）。");
            }
            recognizer.HypothesisGenerated += (_, e) => Post(_prefix + e.Hypothesis.Text);
            recognizer.ContinuousRecognitionSession.ResultGenerated += (_, e) =>
            {
                if (e.Result.Status != SpeechRecognitionResultStatus.Success || e.Result.Confidence == SpeechRecognitionConfidence.Rejected) return;
                _prefix += e.Result.Text;
                Post(_prefix);
            };
            recognizer.ContinuousRecognitionSession.Completed += (_, e) =>
            {
                // 無音が続くと認識が終わるので、聞き取り中ならつなぎ直す。
                Log.Write($"speech session completed: {e.Status}");
                _ui.Post(async _ =>
                {
                    if (!Running || !ReferenceEquals(_recognizer, recognizer)) return;
                    try { await recognizer.ContinuousRecognitionSession.StartAsync(); }
                    catch (Exception error) { Running = false; Failed?.Invoke(Explain(error)); }
                }, null);
            };
            recognizer.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromHours(12);
            await recognizer.ContinuousRecognitionSession.StartAsync();
            _recognizer = recognizer;
            _prefix = "";
            Running = true;
            Log.Write("listening started");
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(Explain(error), error);
        }
    }

    private void Post(string text) => _ui.Post(_ =>
    {
        if (Running && !Suspended) Partial?.Invoke(text);
    }, null);

    /// <summary>1 つの発話が終わったら呼ぶ。次の発話をまっさらな文字起こしから始める。</summary>
    public void ResetUtterance() => _prefix = "";

    public async Task StopAsync()
    {
        if (!Running) return;
        Running = false;
        var recognizer = _recognizer;
        _recognizer = null;
        try
        {
            if (recognizer != null) await recognizer.ContinuousRecognitionSession.StopAsync();
        }
        catch (Exception error)
        {
            Log.Write($"speech stop: {error.Message}");
        }
        recognizer?.Dispose();
    }

    private static string Explain(Exception error) => (uint)error.HResult switch
    {
        0x80045509 => "オンライン音声認識がオフになっています。設定 > プライバシーとセキュリティ > 音声認識 で「オンライン音声認識」をオンにしてください。",
        0x80070005 => "マイクが許可されていません。設定 > プライバシーとセキュリティ > マイク で、デスクトップ アプリのマイク利用を許可してください。",
        _ => $"音声認識を始められません: {error.Message}（設定 > 時刻と言語 > 言語と地域 で、日本語の「音声認識」が入っているかも確かめてください）",
    };

    public void Dispose() => _recognizer?.Dispose();
}

/// <summary>返事を声で読み上げる。</summary>
public sealed class Speaker : IDisposable
{
    private readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly SpeechSynthesizer _synthesizer = new();
    private readonly MediaPlayer _player = new();

    /// <summary>読み上げが終わった。画面を持つスレッドで呼ばれる。</summary>
    public event Action? Finished;

    public Speaker(string locale)
    {
        var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.Equals(locale, StringComparison.OrdinalIgnoreCase));
        if (voice != null) _synthesizer.Voice = voice;
        _player.MediaEnded += (_, _) => _ui.Post(_ => Finished?.Invoke(), null);
        _player.MediaFailed += (_, _) => _ui.Post(_ => Finished?.Invoke(), null);
    }

    public async Task SpeakAsync(string text)
    {
        try
        {
            var stream = await _synthesizer.SynthesizeTextToStreamAsync(text);
            _player.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _player.Play();
        }
        catch (Exception error)
        {
            Log.Write($"speak failed: {error.Message}");
            Finished?.Invoke();
        }
    }

    public void Dispose()
    {
        _player.Dispose();
        _synthesizer.Dispose();
    }
}
