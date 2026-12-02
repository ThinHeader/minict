using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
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
    public int Quality { get; set; } = 80;
    public int TargetFps { get; set; } = 30;
}

/// <summary>
/// 画质档位。Half=true 表示半尺寸发送（读回时 2×2 平均，几乎不花时间）。
/// 中间三档先降质量，实在不行才上半尺寸 —— 分辨率一降字就糊，能不用就不用。
/// </summary>
internal readonly record struct QualityLevel(int Quality, int Fps, bool Half);

/// <summary>
/// 采集主屏并编码为 JPEG。
/// 选 JPEG 不是为了省带宽，是为了省延迟：没有 GOP 和参考帧，任何一帧都能独立解码，
/// 丢帧不会造成画面糊掉。局域网千兆下 30fps 大约 15–30 Mbps，完全可以接受。
/// 后续要换 H.264，只需要替换这个类的输出，协议里 enc 字段改成 h264 即可。
///
/// 两条采集路径，实测（1920×1080，四核无独显的轻薄本）：
///   DXGI Desktop Duplication  读回 6ms
///   GDI  BitBlt / StretchBlt  读回 58–110ms
/// 差的一百毫秒就是「局域网为什么这么卡」的全部答案 —— GDI 抓屏是 CPU 逐行拷，
/// 跟网速一点关系都没有。所以优先 DXGI，拿不到才退回 GDI。
/// </summary>
internal sealed class ScreenSource : IDisposable
{
    /// <summary>
    /// 降档只动帧率和 JPEG 质量，**分辨率永不降**。
    ///
    /// 之前这里后面挂着三档半尺寸（960×540），理由是「帧率掉到 20 以下太卡」。
    /// 实际用下来这是最坏的一种交换：960×540 铺到 1080p 的手机屏上要放大 2 倍，
    /// 文字全成毛边，而用户感知到的第一件事就是「糊」，不是「卡」。
    /// 宁可 16fps 的全尺寸清晰画面，也不要 26fps 的半尺寸糊画面。
    ///
    /// 质量下限也从 50 提到 66：JPEG q50 在文字边缘的块效应非常明显，
    /// q66 以上才勉强能看清小字号。
    /// </summary>
    private static readonly QualityLevel[] Ladder =
    {
        new(85, 30, false),
        new(78, 28, false),
        new(74, 24, false),
        new(70, 20, false),
        new(66, 16, false),
    };

    private readonly ScreenSourceOptions _opt;
    private readonly MemoryStream _buffer = new(512 * 1024);
    private readonly EncoderParameters _encoderParams;
    private readonly Stopwatch _stopwatch = new();
    private int _level;
    private bool _half;

    private enum Path { Undecided, Dxgi, Gdi }

    private DxgiCapture? _dxgi;
    private DesktopCapture? _gdi;
    private Path _path = Path.Undecided;
    private long _probeAt;
    private long _dxgiRetryAt;
    private string? _pathNote;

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

    /// <summary>当前走的是哪条采集路径，界面上要能看见，排查问题全靠它。</summary>
    public string CaptureMode => _path == Path.Dxgi ? "DXGI" : "GDI";

    public string? CaptureNote => _path == Path.Gdi ? _pathNote : null;

    public void UpdateOptions(int targetWidth, int quality)
    {
        _opt.TargetWidth = targetWidth <= 0 ? 0 : Math.Clamp(targetWidth, 640, 3840);
        _opt.Quality = Math.Clamp(quality, 20, 95);
        ApplyEncoder();
        _dstW = 0;
    }

    /// <summary>跑不动就降一档。</summary>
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
        _half = lv.Half;
        UpdateOptions(0, lv.Quality);
    }

    public int CurrentWidth => _opt.TargetWidth;
    public int CurrentQuality => _opt.Quality;
    public int CurrentLevel => _level;

    public string LevelText
    {
        get
        {
            var size = _half ? $"{_srcW / 2}px 半尺寸"
                : _opt.TargetWidth > 0 ? $"{_opt.TargetWidth}px" : $"{_srcW}px";
            if (H264Enabled)
                return $"{CaptureMode} H.264 {_srcW}×{_srcH} @{_opt.TargetFps}fps 8Mbps";
            return $"{CaptureMode} L{_level} {size} q{_opt.Quality} @{_opt.TargetFps}fps";
        }
    }

    /// <summary>最近一帧从采集到出 JPEG 的耗时（不含发送）。</summary>
    public long LastFrameCostMs { get; private set; }

    public bool GrabJpeg(out byte[] data)
    {
        data = Array.Empty<byte>();

        var screen = Screen.PrimaryScreen;
        if (screen is null)
            return false;

        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return false;

        if (bounds.Width != _srcW || bounds.Height != _srcH)
        {
            _srcW = bounds.Width;
            _srcH = bounds.Height;
            FreeScaled();
        }

        try
        {
            // wantW = 0 表示按原始分辨率
            int wantW = _half ? _srcW / 2
                : _opt.TargetWidth > 0 && _opt.TargetWidth < _srcW ? _opt.TargetWidth : 0;
            int wantH = wantW > 0 ? (int)Math.Round((double)wantW * _srcH / _srcW) & ~1 : 0;

            _stopwatch.Restart();
            Bitmap? frame = null;
            bool needScale = false;

            SelectPath();

            if (_path == Path.Dxgi)
            {
                // 桌面没变化时不产生帧，返回 false 让调用方直接空转，
                // 这一点很重要：静止桌面下 CPU 占用可以降到接近 0。
                bool ok = _dxgi!.TryGrab(WaitMs, _half, out frame);

                if (!ok)
                {
                    if (_dxgi.IsReady) return false;
                    // 刚才掉线了（分辨率切换、会话变更、被别的程序抢走），立即重选路径
                    _path = Path.Undecided;
                    _probeAt = 0;
                    SelectPath();
                }
                else if (wantW > 0 && frame!.Width != wantW)
                {
                    // 用户手动指定了一个既不是原生也不是一半的宽度，才需要单独缩
                    needScale = true;
                }
            }

            if (_path == Path.Gdi)
            {
                _gdi ??= new DesktopCapture();
                // GDI 路径直接把缩放合进 StretchBlt，不再单独缩一次
                if (!_gdi.Grab(_srcW, _srcH, wantW > 0 ? wantW : _srcW, wantH > 0 ? wantH : _srcH, out frame))
                    return false;
            }

            if (frame is null) return false;

            int dstW = needScale ? wantW : frame.Width;
            int dstH = needScale ? wantH : frame.Height;

            long tCapture = _stopwatch.ElapsedMilliseconds;
            long tScale = 0;
            Bitmap target = frame;

            if (needScale)
            {
                EnsureScaled(dstW, dstH);
                _stopwatch.Restart();
                _scaledG!.DrawImage(frame!, new Rectangle(0, 0, dstW, dstH),
                    0, 0, _srcW, _srcH, GraphicsUnit.Pixel);
                tScale = _stopwatch.ElapsedMilliseconds;
                target = _scaled!;
            }

            _stopwatch.Restart();
            _buffer.SetLength(0);
            target.Save(_buffer, JpegCodec, _encoderParams);
            data = _buffer.ToArray();
            long tEncode = _stopwatch.ElapsedMilliseconds;

            LastFrameCostMs = tCapture + tScale + tEncode;
            PerfLog.Record(tCapture, tScale, tEncode);
            return data.Length > 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[capture] " + ex.Message);
            return false;
        }
    }

    /// <summary>等待新帧的上限。用一帧的时间预算，超时就说明画面没动。</summary>
    private int WaitMs => Math.Clamp(1000 / Math.Max(1, _opt.TargetFps), 1, 50);

    // ---- H.264 路径 ----

    private H264Encoder? _h264;
    private byte[] _bgraBuf = Array.Empty<byte>();

    /// <summary>编码器是否就绪。握手时靠它决定告诉手机端 enc=h264 还是 jpeg。</summary>
    public bool H264Enabled => _h264?.Ready == true;

    private long _lastIdrRequestMs;

    /// <summary>
    /// 要一个 IDR。做了 400ms 节流：丢帧时每帧都会请求，不节流的话
    /// 连续丢帧会让每一帧都变成关键帧，码率直接翻十倍。
    /// </summary>
    public void RequestKeyFrame()
    {
        long now = Environment.TickCount64;
        if (now - _lastIdrRequestMs < 400) return;
        _lastIdrRequestMs = now;
        _h264?.RequestKeyFrame();
    }

    /// <summary>
    /// 提前把编码器建好。握手 ACK 里要告诉手机端 enc 是什么，
    /// 等到采第一帧才初始化就晚了 —— 那时手机已经按 jpeg 建好解码器。
    /// </summary>
    public void PrepareEncoder() => EnsureH264();

    public string EncoderName => H264Enabled ? "h264" : "jpeg";

    public long LastConvertMs => _h264?.LastConvertMs ?? 0;

    private void EnsureH264()
    {
        int w = _srcW & ~1;
        int h = _srcH & ~1;
        if (_h264?.Ready == true && _h264.Width == w && _h264.Height == h) return;

        _h264?.Dispose();
        _h264 = null;
        if (w < 16 || h < 16) return;

        var enc = new H264Encoder { Gop = 60 };
        if (enc.Initialize(w, h, 30, 8000))
        {
            _h264 = enc;
            Debug.WriteLine($"[h264] 编码器就绪 {w}×{h} @ 8Mbps");
        }
        else
        {
            string why = string.IsNullOrEmpty(enc.LastError) ? "未知" : enc.LastError;
            Debug.WriteLine("[h264] 初始化失败，继续用 JPEG：" + why);
            try
            {
                File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minict-h264.log"),
                    $"{DateTime.Now:HH:mm:ss} init failed: {why}{Environment.NewLine}");
            }
            catch { }
            enc.Dispose();
        }
    }

    /// <summary>
    /// 抓一帧并编成 H.264（Annex B，带起始码）。
    /// 返回 false 表示这一轮没有新画面（静态桌面 DXGI 不产帧），不是出错。
    /// </summary>
    public bool GrabH264(out byte[] data)
    {
        data = Array.Empty<byte>();

        var screen = Screen.PrimaryScreen;
        if (screen is null) return false;

        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;

        if (bounds.Width != _srcW || bounds.Height != _srcH)
        {
            _srcW = bounds.Width;
            _srcH = bounds.Height;
            FreeScaled();
            _h264?.Dispose();
            _h264 = null;
        }

        EnsureH264();
        if (_h264 is null) return false;

        try
        {
            _stopwatch.Restart();
            SelectPath();
            RetryDxgiIfPossible();

            Bitmap? frame = null;
            if (_path == Path.Dxgi)
            {
                bool ok = _dxgi!.TryGrab(WaitMs, false, out frame);
                if (!ok)
                {
                    if (_dxgi.IsReady) return false;
                    _path = Path.Undecided;
                    _probeAt = 0;
                    SelectPath();
                }
            }

            if (_path == Path.Gdi)
            {
                _gdi ??= new DesktopCapture();
                if (!_gdi.Grab(_srcW, _srcH, _srcW, _srcH, out frame)) return false;
            }

            if (frame is null) return false;

            int stride = frame.Width * 4;
            int bytes = stride * frame.Height;
            if (_bgraBuf.Length < bytes) _bgraBuf = new byte[bytes];

            var bd = frame.LockBits(
                new Rectangle(0, 0, frame.Width, frame.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                if (bd.Stride == stride)
                {
                    Marshal.Copy(bd.Scan0, _bgraBuf, 0, bytes);
                }
                else
                {
                    for (int row = 0; row < frame.Height; row++)
                        Marshal.Copy(bd.Scan0 + row * bd.Stride, _bgraBuf, row * stride, stride);
                }
            }
            finally
            {
                frame.UnlockBits(bd);
            }

            long tCopy = _stopwatch.ElapsedMilliseconds;

            var nal = _h264.Encode(_bgraBuf.AsSpan(0, bytes), stride, Environment.TickCount64);
            LastFrameCostMs = _stopwatch.ElapsedMilliseconds;
            PerfLog.Record(tCopy, _h264.LastConvertMs, _h264.LastEncodeMs);

            if (nal is null || nal.Length == 0) return false;
            data = nal;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[h264] 采集编码异常：" + ex.Message);
            return false;
        }
    }


    /// <summary>
    /// 选采集路径：DXGI → GDI。
    ///
    /// DXGI 读回 6ms，是唯一能跑满 30fps 的路；但它对每个输出有 4 路系统级上限，
    /// 投屏/录屏/远程桌面软件（ToDesk、GameViewer、安卓模拟器）各占一路就满了，
    /// 这时 `DuplicateOutput` 返回 E_ACCESSDENIED，只能退回 GDI。
    /// GDI 在虚拟显示器上实测单帧 50–280ms，也就是 2–13fps —— 不是网速的问题。
    ///
    /// 所以 30 秒重试一次：用户中途关掉投屏软件，会自动回到快路径。
    /// </summary>
    private void SelectPath()
    {
        if (_path != Path.Undecided) return;

        var now = Environment.TickCount64;
        if (now < _probeAt) return;
        _probeAt = now + 30_000;

        _dxgi?.Dispose();
        _dxgi = new DxgiCapture();
        if (_dxgi.TryInitialize())
        {
            _path = Path.Dxgi;
            _pathNote = null;
            Debug.WriteLine($"[capture] DXGI 就绪 {_dxgi.Width}×{_dxgi.Height}");
            return;
        }

        var dxgiWhy = _dxgi.FailReason ?? "未知";
        _dxgi.Dispose();
        _dxgi = null;

        _path = Path.Gdi;
        _pathNote = dxgiWhy;
        _dxgiRetryAt = now + 30_000;
        Debug.WriteLine("[capture] 退回 GDI 抓屏 —— " + dxgiWhy);
    }

    /// <summary>
    /// GDI 状态下每 30 秒回头看一次 DXGI 能不能开了。
    ///
    /// 这段以前是缺的：注释写着「30 秒重试一次」，实现却只在抓屏失败时把
    /// _path 重置成 Undecided，也就是说一旦启动时名额被投屏/模拟器占满、
    /// 退回 GDI，就永远不会再回到快路径 —— 关掉那些软件也没用，
    /// 只能重启被控端。实测这台机器上 DXGI 后来又空出来了，
    /// 但进程还在 GDI 上跑 47ms/帧，白白糊了一整场。
    /// </summary>
    internal void RetryDxgiIfPossible()
    {
        if (_path != Path.Gdi) return;
        var now = Environment.TickCount64;
        if (now < _dxgiRetryAt) return;
        _dxgiRetryAt = now + 30_000;

        _path = Path.Undecided;
        _probeAt = 0;
        SelectPath();
    }

    private void EnsureScaled(int dw, int dh)
    {
        if (_scaled is not null && _dstW == dw && _dstH == dh) return;

        FreeScaled();
        _scaled = new Bitmap(dw, dh, PixelFormat.Format32bppRgb);
        ApplyScreenDpi(_scaled);
        _scaledG = Graphics.FromImage(_scaled);
        // 只有用户手动指定了分辨率才会走到这里。Bilinear 就够：
        // HighQualityBilinear 要多花一倍时间做预滤波，而这条路径存在的意义
        // 本来就是省带宽，不是拿画质换时间。
        _scaledG.InterpolationMode = InterpolationMode.Bilinear;
        _scaledG.PixelOffsetMode = PixelOffsetMode.HighQuality;
        _scaledG.CompositingQuality = CompositingQuality.HighSpeed;
        _scaledG.CompositingMode = CompositingMode.SourceCopy;
        _dstW = dw;
        _dstH = dh;
    }

    private void FreeScaled()
    {
        _scaledG?.Dispose();
        _scaledG = null;
        _scaled?.Dispose();
        _scaled = null;
        _dstW = 0;
        _dstH = 0;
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
        FreeScaled();
        _dxgi?.Dispose();
        _gdi?.Dispose();
        _buffer.Dispose();
        // EncoderParameters 的 Dispose 在 Param 已被释放时会 NRE，
        // 进程退出路径上崩在这里没有意义，直接吞掉。
        try { _encoderParams.Dispose(); } catch { }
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

    /// <summary>
    /// 采集线程的节拍器。
    ///
    /// 不能再用 Thread.Sleep 定节拍：Windows 的 Sleep 精度是 15.6ms 的整数倍，
    /// 想睡 13ms 实际会睡 31ms。实测下来 20ms 的采集 + 13ms 的 sleep 变成了 45ms 一帧，
    /// 22fps —— 而那 13ms 的「睡眠」根本没在干活，纯属白等。
    /// </summary>
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _thread;
    private volatile bool _running;
    private int _healthySeconds;
    private int _badSeconds;
    private long _lastLoopMs;

    /// <summary>交互窗口：这段时间内不限速，桌面一变就立刻出帧。</summary>
    private long _hotUntil;

    private bool _preciseTimer;

    public double MeasuredFps { get; private set; }
    public long LastFrameBytes { get; private set; }

    /// <summary>一次完整循环的耗时：采集 + 编码 + 写 socket。</summary>
    public long LastLoopMs => _lastLoopMs;

    /// <summary>当前是不是处在「有人在操作」的高响应状态。</summary>
    public bool IsHot => Environment.TickCount64 < Volatile.Read(ref _hotUntil);

    public FramePump(ScreenSource source) => _source = source;

    public ScreenSource Source => _source;

    /// <summary>
    /// 有输入进来了：立刻唤醒采集，并且接下来 400ms 内按桌面刷新率出帧。
    ///
    /// 这是「点了马上有反应」和「拖窗口跟手」的关键。原来采集是固定 30fps 节拍，
    /// 用户点一下之后桌面变了，但采集线程可能正卡在 sleep 里，最坏要等一整拍（33ms）
    /// 才开始抓，再加上编码 20ms，手指抬起来到看见结果已经是一百多毫秒。
    /// </summary>
    public void Kick()
    {
        Volatile.Write(ref _hotUntil, Environment.TickCount64 + 400);
        _wake.Set();
    }

    /// <summary>
    /// 外部（Session）报上来的「写一帧花了多久」。
    ///
    /// 采集和编码再快，只要写不出去，用户看到的还是滞后的画面。
    /// 之前降档判据只算采集+编码，因为 PostFrame 是异步的，写 socket 的耗时
    /// 根本传不回来 —— 网络一堵，档位纹丝不动，延迟一路涨上去。
    /// </summary>
    public void ReportSendCost(long ms)
    {
        if (ms > Interlocked.Read(ref _sendCostMs))
            Interlocked.Exchange(ref _sendCostMs, ms);
    }

    private long _sendCostMs;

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
        var rateTimer = Stopwatch.StartNew();
        int frames = 0;

        while (_running)
        {
            if (SinkCount == 0)
            {
                if (_preciseTimer)
                {
                    TimerResolution.Release();
                    _preciseTimer = false;
                }
                _wake.WaitOne(200);
                rateTimer.Restart();
                frames = 0;
                continue;
            }

            // 有主控端连着才提精度：没人看的时候没必要让整机时钟跑在 1ms
            if (!_preciseTimer)
            {
                TimerResolution.Acquire();
                _preciseTimer = true;
            }

            // 每隔 30 秒回头试一次 DXGI：投屏软件关掉之后要能自己爬回快路径
            _source.RetryDxgiIfPossible();

            bool hot = IsHot;
            int budgetMs = hot ? 0 : 1000 / Math.Max(1, _source.TargetFps);

            var sw = Stopwatch.StartNew();
            bool produced = false;

            // H.264 优先；没装上编码器就退回逐帧 JPEG。
            // 两条路的产物都塞进同一个 Video 消息，包装格式（起始码）自带，
            // 手机端靠握手里的 enc 决定交给 MediaCodec 还是 BitmapFactory。
            byte[]? payload = null;
            if (_source.H264Enabled)
            {
                if (_source.GrabH264(out var nal) && nal.Length > 0) payload = nal;
            }
            else if (_source.GrabJpeg(out var jpeg) && jpeg.Length > 0)
            {
                payload = jpeg;
            }

            if (payload is not null)
            {
                LastFrameBytes = payload.Length;
                produced = true;

                IFrameSink[] snapshot;
                lock (_sinkLock) snapshot = _sinks.ToArray();
                foreach (var sink in snapshot)
                    sink.PostFrame(payload);
            }

            long elapsedMs = sw.ElapsedMilliseconds;
            _lastLoopMs = elapsedMs;

            if (produced)
                frames++;

            if (rateTimer.ElapsedMilliseconds >= 1000)
            {
                MeasuredFps = frames * 1000.0 / rateTimer.ElapsedMilliseconds;
                frames = 0;
                rateTimer.Restart();

                // 用「单帧耗时 / 目标预算」判档，不要用 fps。
                // 两个原因：
                //   1. DXGI 在静止桌面上一帧都不给，fps 天然是 0，用 fps 判会误降档；
                //   2. fps 低有两种可能——采不过来，或者根本没变化，两者要区别对待。
                //
                // 交互窗口里不判档：那时候的 budget 是 0，按它算必然「超预算」，
                // 一操作就掉画质，松手又升回来，来回抖。
                if (!hot && !_source.H264Enabled)
                {
                    double budget = Math.Max(1, budgetMs);
                    double cost = Math.Max(_source.LastFrameCostMs, _lastLoopMs);
                    cost = Math.Max(cost, Interlocked.Exchange(ref _sendCostMs, 0));

                    if (produced && cost > budget * 1.15)
                    {
                        _healthySeconds = 0;
                        if (++_badSeconds >= 2)
                        {
                            _badSeconds = 0;
                            _source.Downgrade();
                        }
                    }
                    // 回升阈值从 0.55 放到 0.85：0.55 太苛刻，DXGI 路径单帧 30ms
                    // 对 33ms 预算明明是合格的（能跑满 30fps），却永远算不出
                    // 「还有余量」，于是一路停在低档上不来 —— 这也是画面发糊的
                    // 一个来源：机器明明扛得住 q85，却长期停在 q70。
                    else if (produced && cost < budget * 0.85)
                    {
                        _badSeconds = 0;
                        if (++_healthySeconds >= 5)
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
            }

            // 交互态只睡 1ms 让出 CPU（DXGI 自己会阻塞等新帧，GDI 靠这个 1ms 限速，
            // 否则 GDI 路径会变成不睡的死循环，把一个核吃满）。
            int sleep = hot ? 1 : budgetMs - (int)elapsedMs;
            if (sleep > 0)
                _wake.WaitOne(sleep);
        }
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        try { _thread?.Join(1000); } catch { }
        TimerResolution.Release();
        _source.Dispose();
    }
}

/// <summary>
/// 系统定时器精度。
///
/// Windows 默认的时钟中断是 15.6ms，`Thread.Sleep(1)` / `WaitHandle.WaitOne(1)`
/// 实际会睡 15.6ms，`WaitOne(13)` 也是 15.6ms 起。远控这种「每帧差几毫秒都能感觉到」
/// 的场景里，这个粒度直接把 30fps 打成 22fps。
///
/// `timeBeginPeriod(1)` 把时钟中断提到 1ms，代价是空闲时更费电，所以只在
/// 有主控端连着、真在采集的时候打开，断开就还原。
/// </summary>
internal static class TimerResolution
{
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    private static readonly object Lock = new();
    private static int _count;

    public static void Acquire()
    {
        lock (Lock)
        {
            if (_count++ > 0) return;
            try { TimeBeginPeriod(1); } catch { }
        }
    }

    public static void Release()
    {
        lock (Lock)
        {
            if (_count == 0) return;
            if (--_count > 0) return;
            try { TimeEndPeriod(1); } catch { }
        }
    }
}
