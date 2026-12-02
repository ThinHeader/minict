using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MinictAgent;

/// <summary>
/// 把电脑正在播放的声音（默认输出设备的系统混音）抓下来，推给主控端。
///
/// 用 WASAPI loopback：共享模式下它拿到的就是系统正在播的整份混音，
/// 应用怎么放、放什么，它都原样出现在回调里，不需要每个应用配合。
///
/// 传输格式固定 s16le（手机 AudioTrack 最省事的输入），采样率和声道数
/// 跟随设备的混音格式（一般是 48000/2）。握手时把这些数字报给手机端，
/// 它按同样的参数建 AudioTrack，两端就不会对不上。
///
/// 每 40ms 凑一包发送：48000 × 0.04 × 2ch × 2B ≈ 7.7 KB，约 25 包/秒，
/// 总带宽 1.5 Mbps，和 H.264 的 3 Mbps 加起来远低于千兆内网的下限。
/// 电脑安静时样本是全零，直接跳过 —— 空闲零流量。
/// </summary>
internal sealed class AudioStreamService : IDisposable
{
    /// <summary>目标包字节数：40ms @ 48kHz stereo s16。</summary>
    private const int TargetChunkBytes = 7680;

    private WasapiLoopbackCapture? _capture;
    private readonly MemoryStream _accum = new();
    private readonly object _lock = new();
    private Action<byte[]>? _onChunk;

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;

    /// <summary>混音格式能不能读出来。false 表示这台机器没有可用输出设备。</summary>
    public bool Available { get; private set; }

    private volatile bool _streaming;

    /// <summary>
    /// 只初始化设备、读格式，不开始推流。握手时要先把采样率告诉手机端，
    /// 所以这一步必须发生在握手之前。
    /// </summary>
    public void Prepare()
    {
        if (Available) return;
        try
        {
            using var probe = new WasapiLoopbackCapture();
            SampleRate = probe.WaveFormat.SampleRate;
            Channels = probe.WaveFormat.Channels;
            Available = true;
        }
        catch (Exception ex)
        {
            Available = false;
            Debug.WriteLine("[audio] 设备不可用：" + ex.Message);
        }
    }

    /// <summary>
    /// 开始推流。onChunk 在 WASAPI 的回调线程上被调（约 10ms 一次），
    /// 实现方自己负责线程安全 —— 服务端里就是往每条 Session 的发送队列塞包。
    ///
    /// 整个方法必须在任何地方都不抛：调用点在 accept 线程的握手流程里，
    /// 外层的 catch 会把刚握完手的连接整个关掉，表现为「手机一连上就断」。
    /// 失败就退化为无声，原因落到 %TEMP%\minict-audio.log。
    /// </summary>
    public void Start(Action<byte[]> onChunk)
    {
        try
        {
            if (_streaming) return;
            Prepare();
            if (!Available) return;

            _onChunk = onChunk;
            _streaming = true;

            var capture = new WasapiLoopbackCapture();
            _capture = capture;
            capture.DataAvailable += OnData;
            capture.RecordingStopped += (_, e) =>
            {
                // 设备被拔、独占模式冲突等都会走到这里。打日志但不自救：
                // 下一台主控端连上来会重新 Start。
                if (e.Exception is not null)
                    Debug.WriteLine("[audio] 停止：" + e.Exception.Message);
            };
            try
            {
                capture.StartRecording();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[audio] 启动失败：" + ex.Message);
                _streaming = false;
                capture.Dispose();
                _capture = null;
                Available = false;
            }
        }
        catch (Exception ex)
        {
            _streaming = false;
            _capture = null;
            Available = false;
            Log($@"启动失败: {ex}");
        }
    }

    private static void Log(string msg)
    {
        Debug.WriteLine("[audio] " + msg);
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "minict-audio.log"),
                $"{DateTime.Now:HH:mm:ss} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    public void Stop()
    {
        _streaming = false;
        var capture = _capture;
        _capture = null;
        if (capture is null) return;
        try { capture.StopRecording(); } catch { }
        try { capture.Dispose(); } catch { }
        lock (_lock) _accum.SetLength(0);
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (!_streaming) return;
        int n = e.BytesRecorded;
        if (n <= 0) return;

        var fmt = _capture?.WaveFormat;
        if (fmt is null) return;

        // 混音格式一般是 IEEE float（共享模式固定），顺手支持一下 16bit PCM；
        // 24/32bit 整型极少见，遇到就不推了，别为它写一堆转换。
        byte[]? pcm = fmt.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat => FloatToS16(e.Buffer, n),
            WaveFormatEncoding.Pcm when fmt.BitsPerSample == 16 => CopyS16(e.Buffer, n),
            _ => null,
        };
        if (pcm is null) return;

        // 全零 = 电脑没在出声。跳过，空闲时零流量。
        bool silent = true;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            if (pcm[i] != 0 || pcm[i + 1] != 0) { silent = false; break; }
        }
        if (silent) { lock (_lock) _accum.SetLength(0); return; }

        byte[]? chunk = null;
        lock (_lock)
        {
            _accum.Write(pcm, 0, pcm.Length);
            if (_accum.Length >= TargetChunkBytes)
            {
                chunk = _accum.ToArray();
                _accum.SetLength(0);
            }
        }

        var sink = _onChunk;
        if (chunk is not null && sink is not null)
        {
            try { sink(chunk); } catch (Exception ex) { Debug.WriteLine("[audio] push: " + ex.Message); }
        }
    }

    private static byte[] CopyS16(byte[] src, int count)
    {
        var dst = new byte[count];
        Buffer.BlockCopy(src, 0, dst, 0, count);
        return dst;
    }

    /// <summary>
    /// IEEE float [-1,1] → int16。直接 clamp，不做什么软限幅：
    /// 这是「电脑播什么手机就听到什么」，加料反而失真。
    /// </summary>
    private static unsafe byte[] FloatToS16(byte[] src, int count)
    {
        int samples = count / 4;
        var dst = new byte[samples * 2];
        fixed (byte* pSrc = src, pDst = dst)
        {
            float* f = (float*)pSrc;
            short* s = (short*)pDst;
            for (int i = 0; i < samples; i++)
            {
                float v = f[i];
                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                s[i] = (short)(v * 32767f);
            }
        }
        return dst;
    }

    public void Dispose() => Stop();
}
