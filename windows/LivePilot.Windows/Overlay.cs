using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using LivePilot.Core;

namespace LivePilot.Windows;

/// <summary>
/// 画面の上に重ねる、クリックを素通しする透明な表示。状態・聞き取った言葉・返事・枠を出す。
/// 画面の取り込みからは外しているので、Claude には見えない。
/// </summary>
public sealed class OverlayForm : Form
{
    private static readonly Color Key = Color.FromArgb(1, 2, 3);   // この色のところが透ける
    private const int HotKeyId = 1;

    private PilotStatus _status = PilotStatus.Idle;
    private string _transcript = "";
    private string _reply = "";
    private readonly List<(PointF Point, DateTime Start)> _rings = [];
    private readonly List<(RectangleF Rect, string? Label, DateTime Expires)> _boxes = [];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
    private readonly Font _small = new("Yu Gothic UI", 10f, FontStyle.Bold);
    private readonly Font _body = new("Yu Gothic UI", 11.5f);

    /// <summary>Ctrl+Alt+Space が押された。</summary>
    public event Action? HotKeyPressed;

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
        _timer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            _rings.RemoveAll(r => (now - r.Start).TotalSeconds > 0.6);
            _boxes.RemoveAll(b => b.Expires < now);
            if (_rings.Count == 0 && _boxes.Count == 0) _timer.Stop();
            Invalidate();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 重ね表示・クリック素通し・タスクバーに出さない・前面に出ても選ばれない
            cp.ExStyle |= 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // 画面の取り込みに写さない（Windows 10 2004 以降）。
        SetWindowDisplayAffinity(Handle, 0x11);
        RegisterHotKey(Handle, HotKeyId, 0x0002 | 0x0001 | 0x4000, 0x20);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, HotKeyId);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == HotKeyId) HotKeyPressed?.Invoke();
        base.WndProc(ref m);
    }

    public void SetStatus(PilotStatus status) { _status = status; Invalidate(); }
    public void SetTranscript(string text) { _transcript = text; Invalidate(); }
    public void SetReply(string text) { _reply = text; Invalidate(); }

    public void ShowError(string text)
    {
        _status = PilotStatus.Error;
        _reply = text;
        Invalidate();
    }

    /// <summary>クリックした場所に輪を出す。</summary>
    public void Ring(double x, double y)
    {
        _rings.Add((new PointF((float)x, (float)y), DateTime.UtcNow));
        _timer.Start();
        Invalidate();
    }

    public void Annotate(IReadOnlyList<BoxAnnotation> boxes)
    {
        foreach (var b in boxes)
        {
            _boxes.Add((new RectangleF((float)b.X, (float)b.Y, (float)b.Width, (float)b.Height), b.Label, DateTime.UtcNow.AddSeconds(b.Seconds)));
        }
        _timer.Start();
        Invalidate();
    }

    private static (string Label, Color Color) Describe(PilotStatus status) => status switch
    {
        PilotStatus.Listening => ("聞いています", Color.LimeGreen),
        PilotStatus.Hearing => ("聞き取り中（先読みしています）", Color.Turquoise),
        PilotStatus.Thinking => ("考えています", Color.Orange),
        PilotStatus.Acting => ("操作しています", Color.DodgerBlue),
        PilotStatus.Error => ("エラー", Color.OrangeRed),
        _ => ("待機中", Color.Gray),
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        // 透ける色とまざって縁がにじまないよう、なめらかにする処理は使わない。
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        foreach (var (rect, label, _) in _boxes)
        {
            using var pen = new Pen(Color.Gold, 3);
            g.DrawRectangle(pen, rect.X - 3, rect.Y - 3, rect.Width + 6, rect.Height + 6);
            if (string.IsNullOrEmpty(label)) continue;
            var size = g.MeasureString(label, _small);
            var y = rect.Y - size.Height - 10;
            if (y < 4) y = rect.Bottom + 6;
            var box = new RectangleF(rect.X, y, size.Width + 10, size.Height + 4);
            g.FillRectangle(Brushes.Gold, box);
            g.DrawString(label, _small, Brushes.Black, box.X + 5, box.Y + 2);
        }

        var now = DateTime.UtcNow;
        foreach (var (point, start) in _rings)
        {
            var t = (float)Math.Min(1, (now - start).TotalSeconds / 0.6);
            var radius = 8 + 22 * t;
            using var pen = new Pen(Color.DodgerBlue, 3);
            g.DrawEllipse(pen, point.X - radius, point.Y - radius, radius * 2, radius * 2);
        }

        var (statusLabel, color) = Describe(_status);
        var width = Math.Min(680, ClientSize.Width - 80);
        var textWidth = width - 32;
        var lines = new List<(string Text, Font Font, Color Color)> { ("●  " + statusLabel, _small, Color.White) };
        if (_transcript.Length > 0) lines.Add(($"「{_transcript}」", _body, Color.Gainsboro));
        if (_reply.Length > 0) lines.Add((_reply, _body, Color.White));
        var heights = lines.Select(l => g.MeasureString(l.Text, l.Font, textWidth).Height).ToArray();
        var height = Math.Min(400, heights.Sum()) + 22;
        var panel = new RectangleF((ClientSize.Width - width) / 2f, ClientSize.Height - height - 90, width, height);
        using (var background = new SolidBrush(Color.FromArgb(22, 22, 24))) g.FillRectangle(background, panel);
        using (var edge = new Pen(color, 2)) g.DrawRectangle(edge, panel.X, panel.Y, panel.Width, panel.Height);
        var top = panel.Y + 11;
        for (var i = 0; i < lines.Count; i++)
        {
            using var brush = new SolidBrush(lines[i].Color);
            g.DrawString(lines[i].Text, lines[i].Font, brush, new RectangleF(panel.X + 16, top, textWidth, heights[i]));
            top += heights[i];
            if (top > panel.Bottom - 8) break;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}

/// <summary>文字を 1 行入れてもらう小さな窓。</summary>
public static class Prompt
{
    public static string? Ask(string title, string message, bool secret)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterScreen,
            MinimizeBox = false, MaximizeBox = false, TopMost = true, ClientSize = new Size(460, 130),
            Font = new Font("Yu Gothic UI", 10f),
        };
        var label = new Label { Text = message, Left = 14, Top = 12, Width = 432, Height = 40 };
        var box = new TextBox { Left = 14, Top = 56, Width = 432, UseSystemPasswordChar = secret };
        var ok = new Button { Text = "OK", Left = 266, Top = 92, Width = 86, Height = 28, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "キャンセル", Left = 360, Top = 92, Width = 86, Height = 28, DialogResult = DialogResult.Cancel };
        form.Controls.AddRange([label, box, ok, cancel]);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        var value = form.ShowDialog() == DialogResult.OK ? box.Text.Trim() : "";
        return value.Length > 0 ? value : null;
    }
}
