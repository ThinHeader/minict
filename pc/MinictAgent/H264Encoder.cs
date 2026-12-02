using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace MinictAgent;

/// <summary>
/// Media Foundation 的 H.264 编码器封装（IMFTransform）。
///
/// 为什么换掉 JPEG：逐帧 JPEG 每帧都是独立的完整图像，压缩效率比 H.264 低 5–8 倍。
/// 1080p q85 @30fps 要 45–60 Mbps，而 H.264 用 8–12 Mbps 就有更好的观感 ——
/// 静止画面几乎不发数据（P 帧只编残差），滚动时也不会整屏重传。
///
/// 延迟来源只有一个：GOP 长度和 B 帧。这里 B 帧固定 0，GOP 2 秒，
/// 每帧编码后立刻取出码流，不做 lookahead，所以端到端还是"采一帧编一帧"。
///
/// 输入 NV12（MF 的 H.264 编码器只吃 YUV），从 BGRA 转过来要 3–5ms，
/// 记在 LastConvertMs / LastEncodeMs 里，界面上能看见。
/// </summary>
public sealed class H264Encoder : IDisposable
{
    private const uint MF_VERSION = 0x00020070;

    private static readonly Guid MFVideoFormat_H264 =
        new("34363248-0000-0010-8000-00AA00389B71");

    private static readonly Guid MFVideoFormat_NV12 =
        new("3231564E-0000-0010-8000-00AA00389B71");

    private static readonly Guid CLSID_CMSH264EncoderMFT =
        new("6CA50344-051A-4DED-9779-A43305165E35");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out IntPtr ppv);

    // Vortice 的 MFStartup 封装签名和 mfplat 对不上（它是个 bool 重载），直接调原生。
    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    private const uint CLSCTX_INPROC_SERVER = 1;

    private IMFTransform? _mft;
    private byte[] _nv12 = Array.Empty<byte>();
    private int _w;
    private int _h;
    private int _fps;
    private long _pts;            // 100ns
    private long _frame;
    private bool _started;
    private bool _forceKey;
    private int _gop;
    private bool _providesSamples;
    private int _outputBufferSize;

    public bool Ready => _mft is not null;
    public int Width => _w;
    public int Height => _h;

    public long LastConvertMs { get; private set; }
    public long LastEncodeMs { get; private set; }
    public long FramesEncoded => _frame;

    /// <summary>最近一次失败的 HRESULT 描述，排查编码链问题时看它。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>下一个关键帧的帧序号间隔（2 秒一个 IDR，丢包后重同步靠它）。</summary>
    public int Gop
    {
        get => _gop;
        set => _gop = Math.Clamp(value, 1, 600);
    }

    public bool Initialize(int width, int height, int fps, int bitrateKbps)
    {
        Dispose();

        _w = width & ~1;
        _h = height & ~1;
        _fps = Math.Clamp(fps, 1, 120);
        _gop = _fps * 2;
        _pts = 0;
        _frame = 0;
        _started = false;
        _forceKey = true;

        try
        {
            MFStartup(MF_VERSION, 0);

            int hr = CoCreateInstance(
                in CLSID_CMSH264EncoderMFT, IntPtr.Zero, CLSCTX_INPROC_SERVER,
                in MFT_IID, out IntPtr pMft);
            if (hr < 0 || pMft == IntPtr.Zero)
            {
                Debug.WriteLine($"[h264] CoCreateInstance 失败 0x{hr:X8}");
                return false;
            }

            _mft = new IMFTransform(pMft);

            if (!ConfigureOutput(bitrateKbps) || !ConfigureInput())
            {
                Dispose();
                return false;
            }

            // MFT 有两种输出模式：自己分配样本（PROVIDES_SAMPLES），
            // 或者要求调用方预先放一个空样本进去。搞错方向就是 E_INVALIDARG。
            var info = _mft.GetOutputStreamInfo(0);
            _providesSamples = (info.Flags & 0x100) != 0;   // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
            _outputBufferSize = Math.Max((int)info.Size, _w * _h);
            Debug.WriteLine($"outInfo flags={(int)info.Flags:X} size={info.Size}");
            LastError = "";

            _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _started = true;

            _nv12 = new byte[_w * _h * 3 / 2];
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[h264] 初始化异常：" + ex);
            Dispose();
            return false;
        }
    }

    private static readonly Guid MFT_IID = new("bf94c121-5b05-4e6f-8000-ba598961414d");

    private bool ConfigureOutput(int bitrateKbps)
    {
        var t = MediaFactory.MFCreateMediaType();

        t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        t.Set(MediaTypeAttributeKeys.Subtype, MFVideoFormat_H264);
        t.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)Math.Clamp(bitrateKbps, 300, 100_000) * 1000u);
        t.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)2);                 // Progressive
        t.Set(MediaTypeAttributeKeys.FrameSize, Pack(_w, _h));
        t.Set(MediaTypeAttributeKeys.FrameRate, Pack(_fps, 1));
        t.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)_gop);
        // High profile：CABAC + 8x8 变换，同样码率下文字边缘比 Main 干净
        t.Set(MediaTypeAttributeKeys.Mpeg2Profile, (uint)100);

        _mft!.SetOutputType(0, t, 0);
        return true;
    }

    private bool ConfigureInput()
    {
        var t = MediaFactory.MFCreateMediaType();

        t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        t.Set(MediaTypeAttributeKeys.Subtype, MFVideoFormat_NV12);
        t.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)2);
        t.Set(MediaTypeAttributeKeys.FrameSize, Pack(_w, _h));
        t.Set(MediaTypeAttributeKeys.FrameRate, Pack(_fps, 1));
        // 屏幕内容是 sRGB / BT.709，不写这个 MF 会按 BT.601 解释，颜色会偏
        t.Set(MediaTypeAttributeKeys.YuvMatrix, 1u);                          // MFVideoTransferMatrix_BT709

        _mft!.SetInputType(0, t, 0);
        return true;
    }

    private static ulong Pack(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

    /// <summary>请求下一帧编码成 IDR（新连接、丢帧、分辨率变化后必须重来）。</summary>
    public void RequestKeyFrame() => _forceKey = true;

    /// <summary>
    /// 编码一帧。返回 Annex B 码流（带 00 00 00 01 起始码），失败返回 null。
    /// </summary>
    public byte[]? Encode(ReadOnlySpan<byte> bgra, int srcStride, long timestampMs)
    {
        if (_mft is null || _w <= 0) return null;

        var sw = Stopwatch.StartNew();
        unsafe
        {
            fixed (byte* src = bgra)
            fixed (byte* dst = _nv12)
            {
                ConvertBgraToNv12(src, srcStride, dst, _w, _h);
            }
        }
        LastConvertMs = sw.ElapsedMilliseconds;

        sw.Restart();

        int payloadSize = _w * _h * 3 / 2;
        using var buffer = MediaFactory.MFCreateMemoryBuffer(payloadSize);
        buffer.Lock(out IntPtr dstPtr, out _, out _);
        Marshal.Copy(_nv12, 0, dstPtr, payloadSize);
        buffer.Unlock();
        buffer.CurrentLength = payloadSize;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);

        // MF 的时间单位是 100ns。用累计帧序号算，避免系统时间跳变导致帧间隔抖动
        _pts = _frame * 10_000_000L / _fps;
        sample.SampleTime = _pts;
        sample.SampleDuration = 10_000_000L / _fps;

        bool key = _forceKey || (_frame % Math.Max(1, _gop) == 0);
        if (key)
        {
            sample.SampleFlags = 1;   // MFSampleExtension_CleanPoint
            _forceKey = false;
        }

        _frame++;

        try
        {
            _mft.ProcessInput(0, sample, 0);
        }
        catch (Exception ex)
        {
            LastError = $"ProcessInput 0x{ex.HResult:X8} {ex.Message}";
            LastEncodeMs = sw.ElapsedMilliseconds;
            return null;
        }

        var chunks = new List<byte[]>(4);
        int total = 0;

        // 一次输入可能吐出多个包（SPS/PPS 与 IDR 分开时），最多取 8 次防死循环
        for (int guard = 0; guard < 8; guard++)
        {
            // 这个 MFT 不自己分配输出样本，必须由调用方塞一个空样本进去，
            // 只传 null 会直接 E_INVALIDARG —— 这一步卡了很久。
            IMFSample? provided = null;
            IMFMediaBuffer? providedBuffer = null;

            if (!_providesSamples)
            {
                provided = MediaFactory.MFCreateSample();
                providedBuffer = MediaFactory.MFCreateMemoryBuffer(_outputBufferSize);
                provided.AddBuffer(providedBuffer);
            }

            var outBuf = new OutputDataBuffer { StreamID = 0, Sample = provided };
            Result res;
            try
            {
                res = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref outBuf, out var status);

                // 0xC00D6D72 = MF_E_TRANSFORM_NEED_MORE_INPUT，正常情况，说明该喂下一帧了
                if (!res.Success)
                {
                    if (res.Code != unchecked((int)0xC00D6D72))
                        LastError = $"ProcessOutput 0x{res.Code:X8} status={status} size={_outputBufferSize}";
                    break;
                }

                var s = outBuf.Sample;
                if (s is null) break;

                int len = (int)s.TotalLength;
                if (len > 0)
                {
                    var piece = new byte[len];
                    using var contig = s.ConvertToContiguousBuffer();
                    contig.Lock(out IntPtr p, out _, out _);
                    Marshal.Copy(p, piece, 0, len);
                    contig.Unlock();
                    chunks.Add(piece);
                    total += len;
                }

                // MFT 自己分配的样本要还给它；我们提供的那份则自己释放
                if (_providesSamples) s.Dispose();
            }
            finally
            {
                providedBuffer?.Dispose();
                provided?.Dispose();
            }
        }

        LastEncodeMs = sw.ElapsedMilliseconds;

        if (chunks.Count == 0) return null;
        if (chunks.Count == 1) return chunks[0];

        var all = new byte[total];
        int off = 0;
        foreach (var c in chunks)
        {
            Buffer.BlockCopy(c, 0, all, off, c.Length);
            off += c.Length;
        }
        return all;
    }

    /// <summary>
    /// BGRA → NV12，2×2 取平均生成一个色度样本。
    ///
    /// 系数是 BT.709 的定点形式（把 219/255 的缩放提前乘进系数里），
    /// 每像素只剩 3 次乘加和一次移位。之前写成"先算 0..255 再乘 219/255"，
    /// 多了一次乘法和除法，2M 像素下来要 14ms —— 比 H.264 编码本身还贵七倍。
    /// </summary>
    private static unsafe void ConvertBgraToNv12(byte* src, int stride, byte* dst, int w, int h)
    {
        byte* yPlane = dst;
        byte* uvPlane = dst + (long)w * h;

        for (int j = 0; j < h; j += 2)
        {
            byte* row0 = src + (long)j * stride;
            byte* row1 = src + (long)(j + 1) * stride;
            byte* y0 = yPlane + (long)j * w;
            byte* y1 = y0 + w;
            byte* uv = uvPlane + (long)(j >> 1) * w;

            for (int i = 0; i < w; i += 2)
            {
                int o0 = i << 2;
                int o1 = o0 + 4;

                int b00 = row0[o0], g00 = row0[o0 + 1], r00 = row0[o0 + 2];
                int b01 = row0[o1], g01 = row0[o1 + 1], r01 = row0[o1 + 2];
                int b10 = row1[o0], g10 = row1[o0 + 1], r10 = row1[o0 + 2];
                int b11 = row1[o1], g11 = row1[o1 + 1], r11 = row1[o1 + 2];

                // Y  = 16 + (0.2126R + 0.7152G + 0.0722B) * 219/255  →  (47R + 157G + 16B) >> 8
                y0[i] = (byte)(16 + ((47 * r00 + 157 * g00 + 16 * b00) >> 8));
                y0[i + 1] = (byte)(16 + ((47 * r01 + 157 * g01 + 16 * b01) >> 8));
                y1[i] = (byte)(16 + ((47 * r10 + 157 * g10 + 16 * b10) >> 8));
                y1[i + 1] = (byte)(16 + ((47 * r11 + 157 * g11 + 16 * b11) >> 8));

                int r = (r00 + r01 + r10 + r11) >> 2;
                int g = (g00 + g01 + g10 + g11) >> 2;
                int b = (b00 + b01 + b10 + b11) >> 2;

                // U = 128 + (-0.1146R - 0.3854G + 0.5B)    * 224/255  →  (-26R - 87G + 112B) >> 8
                // V = 128 + ( 0.5R    - 0.4542G - 0.0458B) * 224/255  →  (112R - 102G - 10B) >> 8
                int u = 128 + ((-26 * r - 87 * g + 112 * b) >> 8);
                int v = 128 + ((112 * r - 102 * g - 10 * b) >> 8);

                uv[i] = (byte)(u < 0 ? 0 : u > 255 ? 255 : u);
                uv[i + 1] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }
    }

    public void Dispose()
    {
        if (_mft is null) return;

        try
        {
            if (_started)
                _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero);
            _mft.Dispose();
        }
        catch { }

        _mft = null;
        _started = false;
    }
}
