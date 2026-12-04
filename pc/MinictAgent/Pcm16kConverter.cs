using NAudio.Wave;

namespace MinictAgent;

/// <summary>
/// 把任意混音格式转成 SenseVoice 要的 16 kHz / 单声道 / s16le。
///
/// 为什么不用 NAudio 的 WdlResamplingSampleProvider：那是 pull 模型，
/// 得再起一个线程配一块 BufferedWaveProvider 去喂它，而 WASAPI 是 push 回调。
/// 为一次降采样多养一个线程和一块无界缓冲，换来的是延迟和内存的不确定性。
/// 这里在回调里同步算完：48k→16k 就是 3:1 抽取，几百帧的活。
///
/// 降采样必须先低通。直接每 3 个取 1 个，8 kHz 以上的能量会折叠到 4 kHz 以下，
/// 正好砸在语音共振峰上 —— 表现是识别率莫名下降，还查不出原因。
/// 两阶级联一阶低通，截止 6.5 kHz，够用且没有滤波器的延迟问题。
/// </summary>
internal sealed class Pcm16kConverter
{
    private const int TargetRate = 16000;

    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly bool _isFloat;
    private readonly double _step;
    private readonly double _alpha;

    /// <summary>上一块最后一个单声道样本：插值点落在块边界时要用。</summary>
    private double _prev;

    /// <summary>下一个输出点相对当前块起点的位置，可以为负。</summary>
    private double _phase;

    private double _lp1, _lp2;

    public Pcm16kConverter(WaveFormat format)
    {
        _channels = Math.Max(1, format.Channels);
        _isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        _bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        _step = format.SampleRate / (double)TargetRate;
        _alpha = 1 - Math.Exp(-2 * Math.PI * 6500 / Math.Max(1, format.SampleRate));
    }

    public byte[] Convert(byte[] buffer, int count)
    {
        int frameBytes = _bytesPerSample * _channels;
        if (frameBytes <= 0 || count < frameBytes) return Array.Empty<byte>();

        int frames = count / frameBytes;
        var mono = new double[frames];

        // 下混：多声道直接平均。回环是整份系统混音的副本，人声在哪个声道都有可能。
        for (int i = 0; i < frames; i++)
        {
            double sum = 0;
            int off = i * frameBytes;

            for (int c = 0; c < _channels; c++)
            {
                int o = off + c * _bytesPerSample;
                sum += _isFloat
                    ? BitConverter.ToSingle(buffer, o)
                    : BitConverter.ToInt16(buffer, o) / 32768.0;
            }

            double x = sum / _channels;

            // 就地低通，后面插值直接用滤波后的值
            _lp1 += _alpha * (x - _lp1);
            _lp2 += _alpha * (_lp1 - _lp2);
            mono[i] = _lp2;
        }

        // 线性插值重采样。_phase 跨块保留，块边界不会出现咔哒声或相位跳变。
        var outSamples = new short[(int)(frames / _step) + 4];
        int n = 0;
        double t = _phase;

        while (t < frames)
        {
            int i0 = (int)Math.Floor(t);
            double frac = t - i0;

            double a = i0 < 0 ? _prev : mono[i0];
            double b = i0 + 1 >= frames ? a : mono[i0 + 1];

            double v = a + (b - a) * frac;
            if (v > 1) v = 1; else if (v < -1) v = -1;
            outSamples[n++] = (short)(v * 32767);

            t += _step;
        }

        _phase = t - frames;
        _prev = mono[frames - 1];

        if (n == 0) return Array.Empty<byte>();

        var bytes = new byte[n * 2];
        Buffer.BlockCopy(outSamples, 0, bytes, 0, bytes.Length);
        return bytes;
    }
}
