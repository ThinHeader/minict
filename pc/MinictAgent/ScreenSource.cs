using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MinictAgent;

/// <summary>接收视频帧的端点（每个已连接的主控端一个）。</summary>
internal interface IFrameSink
{
    void PostFrame(byte[] jpeg);
}

internal sealed class ScreenSourceOptions
{
    /// <summary>0 表示按屏幕原始分辨率发送，不做缩放。</summary>
    public int TargetWidth { get; set; } = 0;
    public int Quality { get; set; } = 74;
    public int TargetFps { get; set; } = 30;
}

/// <summary>画质档位。Width=0 表示不缩放，直接发原始分辨率。</summary>
internal readonly record struct QualityLevel(int Width, int Quality, int Fps);

/// <summary>
/// GDI 采集主屏并编码为 JPEG。
/// 选 JPEG 不是为了省带宽，是为了省延迟：没有 GOP 和参考帧，任何一帧都能独立解码，
/// 丢帧不会造成画面糊掉。局域网千兆下 30fps 大约 15–30 Mbps，完全可以接受。
/// 后续要换 H.264，只需要替换这个类的输出，协议里 enc 字段改成 h264 即可。
/// </summary>
internal sealed class ScreenSource : IDisposable
{
    /// <summary>
    /// 清晰度优先，而且实测下来「不缩放」同时是最清晰和最快的：
    ///   1920→1600 缩放 33ms + 编码 6ms
    ///   不缩放，直接编 1920  15ms
    /// 缩放比编码还贵五倍，白白糊一道再花时间。所以默认原样发。
    /// 只有 4K 屏才需要缩，那时缩放比例是 0.5，真的能省带宽。
    /// </summary>
    private static readonly QualityLevel[] Ladder =
    {
        new(0, 74, 30),
        new(0, 74, 24),
        new(0, 74, 20),
        new(1600, 68, 24),
        new(1440, 62, 20),
        new(1280, 58, 18),
    };

    private readonly ScreenSourceOptions _opt;
    private readonly MemoryStream _buffer = new(512 * 1024);
    private readonly EncoderParameters _encoderParams;
    private readonly Stopwatch _stopwatch = new();
    private int _level;

    private Bitmap? _full;
    private Graphics? _fullG;
    private Bitmap? _scaled;
    private Graphics? _scaledG;
    private int _srcW;
    private int _srcH;
    private int _dstW;
    private int _dstH;

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public ScreenSource(ScreenSourceOptions options)
    {
        _opt = options;
        _encoderParams = new EncoderParameters(1);
        ApplyEncoder();

        // 先探测一次主屏尺寸，握手阶段就能把真实分辨率告诉主控端
        var bounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        _srcW = bounds.Width;
        _srcH = bounds.Height;
    }

    private void ApplyEncoder()
    {
        _encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)_opt.Quality);
    }

    public int SourceWidth => _srcW;
    public int SourceHeight => _srcH;
    public int TargetFps => _opt.TargetFps;

    public void UpdateOptions(int targetWidth, int quality)
    {
        // 0 是合法值，代表「按原始分辨率发」
        _opt.TargetWidth = targetWidth <= 0 ? 0 : Math.Clamp(targetWidth, 640, 3840);
        _opt.Quality = Math.Clamp(quality, 20, 95);
        ApplyEncoder();
        _dstW = 0;
    }

    /// <summary>跑不动就降一档。降的是帧率和压缩率，分辨率最后才动。</summary>
    public bool Downgrade()
    {
        if (_level >= Ladder.Length - 1) return false;
        ApplyLevel(_level + 1);
        return true;
    }

    public bool Upgrade()
    {
        if (_level <= 0) return false;
        ApplyLevel(_level - 1);
        return true;
    }

    private void ApplyLevel(int level)
    {
        _level = Math.Clamp(level, 0, Ladder.Length - 1);
        var lv = Ladder[_level];
        _opt.TargetFps = lv.Fps;
        UpdateOptions(lv.Width, lv.Quality);
    }

    public int CurrentWidth => _opt.TargetWidth;
    public int CurrentQuality => _opt.Quality;
    public int CurrentLevel => _level;

    public string LevelText
    {
        get
        {
            var size = _scaled is null ? $"{_srcW}px 原生" : $"{_opt.TargetWidth}px";
            return $"L{_level} {size} q{_opt.Quality} @{_opt.TargetFps}fps";
        }
    }

    public bool GrabJpeg(out byte[] data)
    {
        data = Array.Empty<byte>();

        var screen = Screen.PrimaryScreen;
        if (screen is null)
            return false;

        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return false;

        try
        {
            EnsureBuffers(bounds.Width, bounds.Height);

            _stopwatch.Restart();
            _fullG!.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                new Size(bounds.Width, bounds.Height), CopyPixelOperation.SourceCopy);
            long tCapture = _stopwatch.ElapsedMilliseconds;

            long tScale = 0;
            Bitmap target = _full!;

            if (_scaled is not null)
            {
                _stopwatch.Restart();
                _scaledG!.DrawImage(_full!, new Rectangle(0, 0, _dstW, _dstH),
                    0, 0, _srcW, _srcH, GraphicsUnit.Pixel);
                tScale = _stopwatch.ElapsedMilliseconds;
                target = _scaled;
            }

            _stopwatch.Restart();
            _buffer.SetLength(0);
            target.Save(_buffer, JpegCodec, _encoderParams);
            data = _buffer.ToArray();
            long tEncode = _stopwatch.ElapsedMilliseconds;

            PerfLog.Record(tCapture, tScale, tEncode);
            return data.Length > 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[capture] " + ex.Message);
            return false;
        }
    }

    private void EnsureBuffers(int width, int height)
    {
        if (_full is null || _srcW != width || _srcH != height)
        {
            _fullG?.Dispose();
            _full?.Dispose();
            // 必须用 32bppRgb 而不是 PArgb：PArgb 每帧要做 alpha 预乘转换，
            // 在 1080p 上实测多花 40ms 以上。屏幕内容本来就没有 alpha。
            _full = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            ApplyScreenDpi(_full);
            _fullG = Graphics.FromImage(_full);
            _fullG.CompositingMode = CompositingMode.SourceCopy;
            _srcW = width;
            _srcH = height;
            _dstW = 0;
        }

        // TargetWidth=0 或大于源宽：不缩放，直接编码原始帧。
        // 这时把 _scaled 释放掉，GrabJpeg 会走原始位图那条路，省掉 30ms 以上。
        int want = _opt.TargetWidth <= 0 ? _srcW : Math.Min(_opt.TargetWidth, _srcW);

        if (want >= _srcW)
        {
            if (_scaled is not null)
            {
                _scaledG?.Dispose();
                _scaled?.Dispose();
                _scaled = null;
                _scaledG = null;
            }
            _dstW = _srcW;
            _dstH = _srcH;
            return;
        }

        int dw = want;
        int dh = Math.Max(1, (int)Math.Round((double)dw * _srcH / _srcW));
        dh -= dh % 2;
        dw -= dw % 2;

        if (_dstW == dw && _dstH == dh && _scaled is not null)
            return;

        _scaledG?.Dispose();
        _scaled?.Dispose();
        // 用 32bpp 而不是 24bpp：24bpp 在 GDI+ 里每次访问都要做行转换，
        // 缩放本身反而更慢，实测同样尺寸 24bpp 编码 6ms / 32bpp 10ms，
        // 但 24bpp 的缩放路径要多花 5–10ms，整体并不划算。
        _scaled = new Bitmap(dw, dh, PixelFormat.Format32bppRgb);
        ApplyScreenDpi(_scaled);
        _scaledG = Graphics.FromImage(_scaled);
        // 必须 HighQualityBilinear 而不是 Bilinear：普通 Bilinear 缩小不做预滤波，
        // 汉字笔画会出现锯齿断裂、细线直接消失，这就是"画面糊"的另一半原因。
        _scaledG.InterpolationMode = InterpolationMode.HighQualityBilinear;
        _scaledG.PixelOffsetMode = PixelOffsetMode.HighQuality;
        _scaledG.CompositingQuality = CompositingQuality.HighSpeed;
        _scaledG.CompositingMode = CompositingMode.SourceCopy;
        _dstW = dw;
        _dstH = dh;
    }

    /// <summary>
    /// Bitmap 的 DPI 必须和屏幕一致，否则 Graphics 会悄悄插入一次重采样，
    /// 1080p 上白烧 20–30ms。
    /// </summary>
    private static void ApplyScreenDpi(Bitmap bitmap)
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            bitmap.SetResolution(g.DpiX, g.DpiY);
        }
        catch
        {
            bitmap.SetResolution(96f, 96f);
        }
    }

    public void Dispose()
    {
        _scaledG?.Dispose();
        _scaled?.Dispose();
        _fullG?.Dispose();
        _full?.Dispose();
        _buffer.Dispose();
        _encoderParams.Dispose();
    }
}

/// <summary>
/// 全局唯一的采集泵：一次采集，分发给所有连接的主控端。
/// 三台手机同时看同一台电脑时，CPU 开销和一台一样。
/// </summary>
internal sealed class FramePump : IDisposable
{
    private readonly ScreenSource _source;
    private readonly List<IFrameSink> _sinks = new();
    private readonly object _sinkLock = new();
    private Thread? _thread;
    private volatile bool _running;
    private int _healthySeconds;
    private int _badSeconds;

    public double MeasuredFps { get; private set; }
    public long LastFrameBytes { get; private set; }

    public FramePump(ScreenSource source) => _source = source;

    public ScreenSource Source => _source;

    public void AddSink(IFrameSink sink)
    {
        lock (_sinkLock) _sinks.Add(sink);
    }

    public void RemoveSink(IFrameSink sink)
    {
        lock (_sinkLock) _sinks.Remove(sink);
    }

    public int SinkCount
    {
        get { lock (_sinkLock) return _sinks.Count; }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "minict-capture",
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    private void Loop()
    {
        var frameTimer = Stopwatch.StartNew();
        var fpsTimer = Stopwatch.StartNew();
        int frames = 0;

        while (_running)
        {
            if (SinkCount == 0)
            {
                Thread.Sleep(200);
                fpsTimer.Restart();
                frames = 0;
                continue;
            }

            long startTicks = frameTimer.ElapsedTicks;

            if (_source.GrabJpeg(out var jpeg) && jpeg.Length > 0)
            {
                LastFrameBytes = jpeg.Length;
                frames++;

                IFrameSink[] snapshot;
                lock (_sinkLock) snapshot = _sinks.ToArray();
                foreach (var sink in snapshot)
                    sink.PostFrame(jpeg);
            }

            if (fpsTimer.ElapsedMilliseconds >= 1000)
            {
                MeasuredFps = frames * 1000.0 / fpsTimer.ElapsedMilliseconds;
                frames = 0;
                fpsTimer.Restart();

                // 用「实测 / 目标」判断，不能用固定阈值：目标已经降到 20fps 时，
                // 固定 27fps 的升级阈值永远达不到，画面会永久锁死在最低档。
                double target = Math.Max(1, _source.TargetFps);
                double ratio = MeasuredFps / target;

                if (ratio < 0.6)
                {
                    _healthySeconds = 0;
                    _badSeconds++;
                    // 连续 2 秒不达标才降，避免一次 GC 抖动就掉档
                    if (_badSeconds >= 2)
                    {
                        _badSeconds = 0;
                        _source.Downgrade();
                    }
                }
                else if (ratio >= 0.95)
                {
                    _badSeconds = 0;
                    if (++_healthySeconds >= 8)
                    {
                        _healthySeconds = 0;
                        _source.Upgrade();
                    }
                }
                else
                {
                    _healthySeconds = 0;
                    _badSeconds = 0;
                }
            }

            int budgetMs = 1000 / Math.Max(1, _source.TargetFps);
            int elapsedMs = (int)((frameTimer.ElapsedTicks - startTicks) * 1000 / Stopwatch.Frequency);
            int sleep = budgetMs - elapsedMs;
            if (sleep > 1)
                Thread.Sleep(sleep);
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _thread?.Join(1000); } catch { }
        _source.Dispose();
    }
}
