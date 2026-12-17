using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LivePilot.Core;

namespace LivePilot.Windows;

/// <summary>
/// 設定。%APPDATA%\LivePilot\settings.json に置く。API キーは Windows の仕組み（DPAPI）で暗号化して入れる。
/// </summary>
public sealed class WinSettings
{
    public string Model { get; set; } = "claude-opus-5-5";
    public string Effort { get; set; } = "low";
    public bool FastMode { get; set; }
    public bool SpeakReplies { get; set; }
    public bool Fallbacks { get; set; } = true;
    /// <summary>Claude に送るコマの長辺（ピクセル）。</summary>
    public int MaxLongEdge { get; set; } = 1440;
    /// <summary>画面を取り込む速さ（1 秒あたりのコマ数）。</summary>
    public int FramesPerSecond { get; set; } = 5;
    public int MaxSteps { get; set; } = 40;
    public string Locale { get; set; } = "ja-JP";
    public double SpeculateAfter { get; set; } = 0.25;
    public double CommitAfter { get; set; } = 0.7;
    public string? EncryptedApiKey { get; set; }
    /// <summary>Claude へのつなぎ方。Auto / Api / ClaudeCode。</summary>
    public string Backend { get; set; } = "Auto";
    /// <summary>claude コマンドの場所。空なら自動で探す。</summary>
    public string? ClaudeCodePath { get; set; }

    private static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LivePilot");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static WinSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<WinSettings>(File.ReadAllText(FilePath)) ?? new WinSettings();
            }
        }
        catch (Exception error)
        {
            Log.Write($"settings load failed: {error.Message}");
        }
        return new WinSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
    }

    public string? GetApiKey()
    {
        var env = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        if (string.IsNullOrEmpty(EncryptedApiKey)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(EncryptedApiKey), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception error)
        {
            Log.Write($"api key unreadable: {error.Message}");
            return null;
        }
    }

    public void SetApiKey(string key)
    {
        EncryptedApiKey = Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
        Save();
    }

    /// <summary>共通の頭脳部分に渡す設定を、いまの値で作り直す。</summary>
    public void ApplyTo(PilotSettings target)
    {
        target.Model = Model;
        target.Effort = Effort;
        target.FastMode = FastMode;
        target.Fallbacks = Fallbacks;
        target.MaxSteps = MaxSteps;
        target.SpeculateAfter = SpeculateAfter;
        target.CommitAfter = CommitAfter;
        target.ApiKey = GetApiKey();
        target.Backend = Enum.TryParse<PilotBackendKind>(Backend, ignoreCase: true, out var kind) ? kind : PilotBackendKind.Auto;
        target.ClaudeCodePath = string.IsNullOrWhiteSpace(ClaudeCodePath) ? null : ClaudeCodePath;
        target.BaseUrl = Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL");
        target.SystemPrompt = Prompts.Windows;
    }
}

/// <summary>%LOCALAPPDATA%\LivePilot\livepilot.log に書く。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePilot", "livepilot.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, $"{DateTime.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // ログが書けなくても動きは止めない。
        }
    }
}
