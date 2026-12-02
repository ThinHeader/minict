using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace MinictAgent;

/// <summary>
/// 语音识别时浮在桌面底部的音波窗口。
///
/// 三条硬性约束，缺一条就会把语音输入搞坏：
/// 1. 绝对不能抢焦点 —— 抢了焦点，识别出来的文字就会粘到自己身上；
/// 2. 不能出现在任务栏和 Alt+Tab 里，否则用户会被这个突然冒出来的窗口搞懵；
/// 3. 鼠标要能穿透，不能挡住被控端正在操作的位置。
/// </summary>
internal sealed class VoiceOverlayForm : Form
{
    private const int W = 412;
    private const int H = 104;
    private const int BarCount = 10;
    private const int BarWidth = 5;
    private const int BarGap = 5;

    private readonly System.Windows.Forms.Timer _anim;
    private readonly System.Windows.Forms.Timer _fade;
    private readonly float[] _bars = new float[BarCount];
    private readonly float[] _phase = new float[BarCount];

    private float _level;
    private float _targetLevel;
    private double _tick;
    private string _title = "正在聆听…";
    private string _text = "";

    public VoiceOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(W, H);
        BackColor = Color.FromArgb(16, 16, 22);
        AllowTransparency = true;
        Opacity = 0;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9f);

        // 圆角用 Region 裁，不用逐像素透明：
        // WinForms 的窗体不支持 per-pixel alpha，TransparencyKey 会把圆角画成锯齿，
        // Region 裁形 + 整体 97% 不透明度是最省事又不会出黑边画法的组合。
        ApplyRoundedRegion();

        // 随机相位，让每根柱子不同步，看起来才像真实声波而不是整体呼吸
        var rnd = new Random();
        for (int i = 0; i < BarCount; i++)
        {
            _phase[i] = (float)(rnd.NextDouble() * Math.PI * 2);
            _bars[i] = 8f;
        }

        _anim = new System.Windows.Forms.Timer { Interval = 33 };
        _anim.Tick += (_, _) => Animate();

        _fade = new System.Windows.Forms.Timer { Interval = 16 };
        _fade.Tick += (_, _) => FadeTick();

        PlaceAtBottomCenter();
    }

    protected override bool ShowWithoutActivation => true;

    private void ApplyRoundedRegion()
    {
        using var path = Rounded(new Rectangle(0, 0, W, H), 20);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT，鼠标穿透
            return cp;
        }
    }

    private void PlaceAtBottomCenter()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        Location = new Point(wa.Left + (wa.Width - W) / 2, wa.Bottom - H - 48);
    }

    public void ShowForRecognition(string engine)
    {
        PlaceAtBottomCenter();
        _title = "正在聆听…";
        _text = "";
        _targetLevel = 0;
        _level = 0;
        for (int i = 0; i < BarCount; i++) _bars[i] = 8f;

        if (!Visible) Show();
        _fade.Stop();
        Opacity = 0.96;
        _anim.Start();
        Invalidate();
    }

    /// <summary>由语音引擎的 AudioLevel 驱动，0–100。</summary>
    public void SetLevel(int level)
    {
        _targetLevel = Math.Clamp(level, 0, 100);
    }

    public void SetState(string title, string text)
    {
        if (IsDisposed) return;

        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => SetState(title, text))); } catch { }
            return;
        }

        _title = title;
        _text = text ?? "";
        Invalidate();
    }

    public void FadeOut()
    {
        if (IsDisposed) return;

        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(FadeOut)); } catch { }
            return;
        }

        _anim.Stop();
        _fade.Start();
    }

    private void FadeTick()
    {
        Opacity -= 0.08;
        if (Opacity <= 0.02)
        {
            _fade.Stop();
            Opacity = 0;
            _anim.Stop();
            Hide();
        }
    }

    private void Animate()
    {
        _tick += 0.18;

        // 音量往目标值平滑靠拢，SAPI 的电平事件稀疏且跳变，直接画会一顿一顿
        _level += (_targetLevel - _level) * 0.28f;

        float energy = 0.16f + _level / 100f * 0.84f;

        for (int i = 0; i < BarCount; i++)
        {
            // 传播式正弦包络 + 每个柱子独立相位，避免整排一起上下跳
            double wave = 0.5 + 0.5 * Math.Sin(_tick + i * 0.55 + _phase[i]);
            float target = 6f + (float)wave * energy * 46f;
            _bars[i] += (target - _bars[i]) * 0.42f;
        }

        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        var panel = new Rectangle(0, 0, W - 1, H - 1);
        using (var path = Rounded(panel, 20))
        using (var bg = new SolidBrush(Color.FromArgb(255, 16, 16, 22)))
        using (var border = new Pen(Color.FromArgb(70, 63, 70, 86), 1f))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        // 左侧麦克风状态点，随音量脉动
        float pulse = 0.42f + _level / 100f * 0.58f;
        int dotX = 34;
        int dotY = H / 2;
        using (var glow = new SolidBrush(Color.FromArgb((int)(70 * pulse), 96, 165, 250)))
            g.FillEllipse(glow, dotX - 13, dotY - 13, 26, 26);
        using (var dot = new SolidBrush(Color.FromArgb(255, 96, 165, 250)))
            g.FillEllipse(dot, dotX - 6, dotY - 6, 12, 12);

        // 音波柱
        int barsLeft = 60;
        int barsTotal = BarCount * BarWidth + (BarCount - 1) * BarGap;
        int baseline = H / 2;

        using (var barBrush = new LinearGradientBrush(
                   new Rectangle(barsLeft, 20, barsTotal, H - 40),
                   Color.FromArgb(96, 165, 250),
                   Color.FromArgb(167, 139, 250),
                   LinearGradientMode.Vertical))
        {
            for (int i = 0; i < BarCount; i++)
            {
                float h = Math.Max(6f, Math.Min(_bars[i], H - 26f));
                float x = barsLeft + i * (BarWidth + BarGap);
                float y = baseline - h / 2f;

                using var barPath = Rounded(new RectangleF(x, y, BarWidth, h), BarWidth / 2f);
                g.FillPath(barBrush, barPath);
            }
        }

        int textLeft = barsLeft + barsTotal + 22;
        int textWidth = W - textLeft - 24;

        using (var titleFont = new Font("Microsoft YaHei UI", 9f))
        using (var bodyFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold))
        using (var titleBrush = new SolidBrush(Color.FromArgb(161, 161, 170)))
        using (var bodyBrush = new SolidBrush(Color.FromArgb(244, 244, 245)))
        using (var fmt = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        {
            g.DrawString(_title, titleFont, titleBrush, new RectangleF(textLeft, 28, textWidth, 18), fmt);

            var body = string.IsNullOrEmpty(_text) ? "说完松开即上屏" : _text;
            g.DrawString(body, bodyFont, bodyBrush, new RectangleF(textLeft, 50, textWidth, 26), fmt);
        }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
        => Rounded(new RectangleF(r.X, r.Y, r.Width, r.Height), radius);

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _anim.Stop();
            _fade.Stop();
            _anim.Dispose();
            _fade.Dispose();
        }
        base.Dispose(disposing);
    }
}
