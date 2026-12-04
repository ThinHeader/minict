using System.Media;
using MinictAgent;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SherpaOnnx;

namespace LoopbackProbe;

/// <summary>
/// 回环音源自检。
///
/// 三件事，缺一不可：
/// 1. 重采样器的数学正确性 —— 48k/44.1k 降 16k 后频率和幅度必须还在原位。
///    这一步不做，识别率掉了也查不出是滤波写错还是模型不合适。
/// 2. 回环真的能采到系统播放的声音 —— 用系统提示音当激励源，不需要人说话。
/// 3. 采到的音频能喂进 SenseVoice 不炸 —— 铃声不是人声，文本没意义，验证的是管线。
///
/// 用法：dotnet run --project tools/LoopbackProbe -- [模型目录] [wav 路径]
/// 模型目录默认取被控端 Release 产物里的 models/sense-voice。
/// </summary>
internal static class Program
{
    private static int _fail;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        string modelDir = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "pc", "MinictAgent", "bin", "Release",
                "net8.0-windows", "models", "sense-voice"));

        string? wav = args.Length > 1 ? args[1] : null;

        Check("48k 立体声 float", () => ProbeResampler(48000, 2, 1000, floatInput: true));
        Check("44.1k 单声道 s16", () => ProbeResampler(44100, 1, 800, floatInput: false));
        Check("96k 立体声 float", () => ProbeResampler(96000, 2, 1200, floatInput: true));
        Check("音源枚举与按名打开", ProbeVoiceSource);

        byte[] captured = CaptureLoopback(wav, out int peak, out double seconds);
        Check("回环采到非静音音频", () =>
        {
            if (peak < 100) throw new Exception($"峰值只有 {peak}，回环没采到声音");
            if (seconds < 0.3) throw new Exception($"只采到 {seconds:F2}s");
            return $"峰值 {peak}，时长 {seconds:F2}s";
        });

        if (Directory.Exists(modelDir))
        {
            Check("SenseVoice 解码", () => Decode(modelDir, captured));
        }
        else
        {
            Console.WriteLine($"[跳过] 模型目录不存在：{modelDir}");
        }

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? "全部通过" : $"{_fail} 项失败");
        return _fail;
    }

    /// <summary>
    /// 走一遍用户实际会走的路：枚举音源 → 按显示名找到那台输出设备 → 打开 → 采集。
    /// 设备名匹配是最容易出错的一环（同名设备、括号里的驱动名、插拔后重排），必须真跑。
    ///
    /// 注意：WASAPI loopback 在设备上没有任何音频流时**根本不会产生回调**，
    /// 不是"回调里全是零"。所以必须对着有声音的设备测，否则会误判成代码有问题。
    /// </summary>
    private static string ProbeVoiceSource()
    {
        var all = VoiceSource.All();
        var loops = all.Where(s => s.IsLoopback).ToList();
        var mics = all.Where(s => !s.IsLoopback).ToList();

        if (loops.Count == 0) throw new Exception("一个输出设备都没枚举到");

        // 挑默认输出设备：SoundPlayer 往它放声音，回环也就有流可采。
        // 它有可能是同名设备里的某一个（后面带 #2），所以用前缀匹配。
        string defaultName;
        using (var en = new MMDeviceEnumerator())
        using (var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            defaultName = def.FriendlyName;

        var target = loops.FirstOrDefault(s =>
                         s.Name == defaultName || s.Name.StartsWith(defaultName + " #", StringComparison.Ordinal))
                     ?? loops[0];

        var opened = VoiceSource.OpenRender(target.Name);
        if (opened is null) throw new Exception($"按名打开失败：{target.Name}");

        var (dev, owner) = opened.Value;
        int bytes = 0;

        try
        {
            using var cap = new WasapiLoopbackCapture(dev);
            cap.DataAvailable += (_, e) => Interlocked.Add(ref bytes, e.BytesRecorded);
            cap.StartRecording();

            try
            {
                using var player = new SoundPlayer(FindSystemWav());
                player.Load();
                player.Play();
            }
            catch { /* 播放失败就没声音，下面按失败报 */ }

            Thread.Sleep(900);
            cap.StopRecording();
        }
        finally
        {
            try { dev.Dispose(); } catch { }
            try { owner.Dispose(); } catch { }
        }

        if (bytes == 0) throw new Exception($"{target.Name} 上有声音却收不到回调");

        // 同名设备会被加上 #2 后缀，这些名字必须能被原样解析回来
        foreach (var s in loops)
        {
            var r = VoiceSource.Resolve(s.Persist);
            if (!r.IsLoopback || r.Name != s.Name)
                throw new Exception($"持久化往返失败：{s.Persist} → {r.Label}");
        }

        return $"{mics.Count} 个麦克风 / {loops.Count} 台输出设备，" +
               $"{target.Name} 采集 {bytes} 字节，持久化往返正常";
    }

    private static void Check(string name, Func<string> body)
    {
        try
        {
            Console.WriteLine($"[通过] {name} —— {body()}");
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine($"[失败] {name} —— {ex.Message}");
        }
    }

    /// <summary>
    /// 造一段已知的正弦，过一遍转换器，再量回来。
    /// 频率能上下漂但幅度不能塌——塌了就说明低通系数写错，把语音的共振峰一起滤掉了。
    /// </summary>
    private static string ProbeResampler(int rate, int channels, double freq, bool floatInput)
    {
        const double amp = 0.5;
        const double secondsIn = 1.0;
        int frames = (int)(rate * secondsIn);
        var input = new byte[frames * channels * (floatInput ? 4 : 2)];

        for (int i = 0; i < frames; i++)
        {
            double v = amp * Math.Sin(2 * Math.PI * freq * i / rate);

            for (int c = 0; c < channels; c++)
            {
                int off = (i * channels + c) * (floatInput ? 4 : 2);
                if (floatInput)
                    BitConverter.GetBytes((float)v).CopyTo(input, off);
                else
                    BitConverter.GetBytes((short)(v * 32767)).CopyTo(input, off);
            }
        }

        var format = floatInput
            ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels)
            : new WaveFormat(rate, 16, channels);

        var conv = new Pcm16kConverter(format);
        byte[] pcm = conv.Convert(input, input.Length);

        int samples = pcm.Length / 2;
        if (samples == 0) throw new Exception("转换后没有任何样本");

        var s = new short[samples];
        Buffer.BlockCopy(pcm, 0, s, 0, pcm.Length);

        int peak = 0;
        int zeroCrossings = 0;

        for (int i = 0; i < samples; i++)
        {
            int abs = Math.Abs((int)s[i]);
            if (abs > peak) peak = abs;

            if (i > 0 && s[i - 1] < 0 && s[i] >= 0) zeroCrossings++;
        }

        double outSeconds = samples / 16000.0;
        double measuredFreq = zeroCrossings / outSeconds;
        double peakRatio = peak / 32767.0;

        if (Math.Abs(outSeconds - secondsIn) > 0.05)
            throw new Exception($"时长 {outSeconds:F3}s，应为 {secondsIn:F3}s");

        if (Math.Abs(measuredFreq - freq) > freq * 0.1)
            throw new Exception($"频率 {measuredFreq:F0}Hz，应为 {freq:F0}Hz");

        if (peakRatio < amp * 0.75 || peakRatio > amp * 1.05)
            throw new Exception($"幅度 {peakRatio:F3}，应约为 {amp:F3}");

        return $"{rate}Hz→16kHz，{measuredFreq:F0}Hz 幅度 {peakRatio:F2}，{outSeconds:F2}s";
    }

    /// <summary>
    /// 用系统提示音当激励源采一段回环。不需要人说话，也不需要装任何远程软件——
    /// 回环的语义就是"这台电脑正在放什么"，提示音和远程语音走的是同一条通路。
    /// </summary>
    private static byte[] CaptureLoopback(string? wavPath, out int peak, out double seconds)
    {
        string wav = wavPath ?? FindSystemWav();

        using var en = new MMDeviceEnumerator();
        using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        Console.WriteLine($"[信息] 默认输出设备：{dev.FriendlyName}");
        Console.WriteLine($"[信息] 激励音频：{wav}");

        using var cap = new WasapiLoopbackCapture(dev);
        Console.WriteLine($"[信息] 混音格式：{cap.WaveFormat.SampleRate}Hz " +
                          $"{cap.WaveFormat.Channels}ch {cap.WaveFormat.Encoding} " +
                          $"{cap.WaveFormat.BitsPerSample}bit");

        var conv = new Pcm16kConverter(cap.WaveFormat);
        var collected = new List<byte>();
        var gate = new object();
        long raw = 0;

        cap.DataAvailable += (_, e) =>
        {
            Interlocked.Add(ref raw, e.BytesRecorded);
            byte[] p = conv.Convert(e.Buffer, e.BytesRecorded);
            if (p.Length > 0) lock (gate) collected.AddRange(p);
        };

        cap.StartRecording();
        Thread.Sleep(300);

        try
        {
            using var reader = new WaveFileReader(wav);
            using var player = new SoundPlayer(wav);
            player.Load();
            player.Play();

            // 等播放完再收尾。提示音一般不到 1 秒，留足余量，
            // 但别等太久——空转的采样全是零，会把峰值统计冲淡。
            Thread.Sleep((int)Math.Min(4000, reader.TotalTime.TotalMilliseconds) + 600);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[警告] 播放激励音频失败：{ex.Message}");
            Thread.Sleep(800);
        }

        cap.StopRecording();

        byte[] pcm;
        lock (gate) pcm = collected.ToArray();

        int samples = pcm.Length / 2;
        peak = 0;
        for (int i = 0; i < samples; i++)
        {
            int abs = Math.Abs((int)BitConverter.ToInt16(pcm, i * 2));
            if (abs > peak) peak = abs;
        }

        seconds = samples / 16000.0;
        Console.WriteLine($"[信息] 收到原始 {raw} 字节，转换后 {samples} 个采样");

        if (pcm.Length > 0)
        {
            string outFile = Path.Combine(AppContext.BaseDirectory, "loop-captured.wav");
            WriteWav(outFile, pcm, 16000);
            Console.WriteLine($"[信息] 采到的音频已存：{outFile}");
        }

        return pcm;
    }

    private static string FindSystemWav()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

        string[] candidates =
        {
            "Windows Notify System Generic.wav",
            "Alarm01.wav",
            "notify.wav",
            "Windows Ding.wav",
            "chimes.wav",
        };

        foreach (var name in candidates)
        {
            string p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }

        foreach (var p in Directory.EnumerateFiles(dir, "*.wav").Take(1))
            return p;

        throw new FileNotFoundException("系统没有可用的 wav 提示音，请手动指定第二个参数");
    }

    private static string Decode(string modelDir, byte[] pcm)
    {
        if (pcm.Length == 0) throw new Exception("没有可解码的音频");

        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.SenseVoice.Model = Path.Combine(modelDir, "model.int8.onnx");
        config.ModelConfig.SenseVoice.Language = "auto";
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        config.ModelConfig.Tokens = Path.Combine(modelDir, "tokens.txt");
        config.ModelConfig.NumThreads = 2;
        config.ModelConfig.Provider = "cpu";

        using var rec = new OfflineRecognizer(config);

        int samples = pcm.Length / 2;
        var floats = new float[samples];
        for (int i = 0; i < samples; i++)
            floats[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var stream = rec.CreateStream();
        stream.AcceptWaveform(16000, floats);
        rec.Decode(stream);
        string text = (stream.Result.Text ?? "").Trim();
        sw.Stop();

        // 铃声不是人声，文本内容无意义。这里验的是"能跑完、不抛异常、耗时可接受"。
        return $"解码 {sw.ElapsedMilliseconds}ms，输出「{text}」";
    }

    private static void WriteWav(string path, byte[] pcm, int rate)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);

        int dataLen = pcm.Length;
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataLen);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(dataLen);
        w.Write(pcm);
    }
}
