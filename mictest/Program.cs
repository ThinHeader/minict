using NAudio.Wave;

// 麦克风诊断工具。
// 无参数            → 逐个录音设备试采 1.2 秒，报告回调数、峰值、RMS
// out               → 列出扬声器设备
// play <dev> <wav>  → 把 wav 播到指定扬声器（用于"外放给麦克风听"的闭环测试）
// loop <rec> <out> <wav> <sec>
//                   → 边放边录，报告麦克风是否真的听到了
// stream <modelDir> <wav>
//                   → 按实时路径的方式（每 100ms 一块）喂给流式识别器，
//                     逐块打印识别结果。验证的是被控端 OnAudio 里那段逻辑。

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length > 0 && args[0] == "out")
{
    ListOutputs();
    return;
}

if (args.Length >= 4 && args[0] == "setvol")
{
    SetVol(args[1], args[2], float.Parse(args[3]));
    return;
}

if (args.Length >= 2 && args[0] == "stereo")
{
    StereoProbe(int.Parse(args[1]), args.Length >= 3 ? int.Parse(args[2]) : 48000, args.Length >= 4 ? int.Parse(args[3]) : 3);
    return;
}

if (args.Length > 0 && args[0] == "default")
{
    Defaults();
    return;
}

if (args.Length > 0 && args[0] == "vol")
{
    ListVolumes();
    return;
}

if (args.Length > 0 && args[0] == "meter")
{
    Meter(args.Length >= 2 ? int.Parse(args[1]) : 8);
    return;
}

if (args.Length >= 3 && args[0] == "play")
{
    Play(int.Parse(args[1]), args[2]);
    return;
}

if (args.Length >= 5 && args[0] == "loop")
{
    Loop(int.Parse(args[1]), int.Parse(args[2]), args[3], double.Parse(args[4]));
    return;
}

if (args.Length >= 3 && args[0] == "stream")
{
    StreamDecode(args[1], args[2]);
    return;
}

if (args.Length >= 3 && args[0] == "offline")
{
    OfflineDecode(args[1], args[2], args.Length >= 4 ? args[3] : "auto");
    return;
}

ScanInputs();

/// <summary>
/// 完全照搬 VoiceRecognizer.OnAudio 的喂法：100ms 一块、每块后面 while(IsReady) Decode。
/// 这是实时链路真正跑的分支，整段一次性喂进去测不到它。
/// </summary>
static void StreamDecode(string modelDir, string wavPath)
{
    var config = new SherpaOnnx.OnlineRecognizerConfig();
    config.FeatConfig.SampleRate = 16000;
    config.FeatConfig.FeatureDim = 80;
    config.ModelConfig.Transducer.Encoder = Path.Combine(modelDir, "encoder-epoch-99-avg-1.onnx");
    config.ModelConfig.Transducer.Decoder = Path.Combine(modelDir, "decoder-epoch-99-avg-1.onnx");
    config.ModelConfig.Transducer.Joiner = Path.Combine(modelDir, "joiner-epoch-99-avg-1.onnx");
    config.ModelConfig.Tokens = Path.Combine(modelDir, "tokens.txt");
    config.ModelConfig.NumThreads = 2;
    config.ModelConfig.Provider = "cpu";
    config.ModelConfig.Debug = 0;
    config.DecodingMethod = "greedy_search";
    config.EnableEndpoint = 0;

    using var recognizer = new SherpaOnnx.OnlineRecognizer(config);
    using var stream = recognizer.CreateStream();

    // 读 wav：只要 16k / 16bit / 单声道
    using var reader = new WaveFileReader(wavPath);
    var fmt = reader.WaveFormat;
    Console.WriteLine($"wav: {fmt.SampleRate}Hz {fmt.BitsPerSample}bit {fmt.Channels}ch  {reader.TotalTime.TotalSeconds:F1}s");

    using var pcm = new WaveFormatConversionStream(
        new WaveFormat(16000, 16, 1), reader);

    const int chunkBytes = 3200;   // 100ms @ 16k/16bit
    var buffer = new byte[chunkBytes];
    string last = "";
    int chunks = 0;
    var sw = System.Diagnostics.Stopwatch.StartNew();

    while (true)
    {
        int read = pcm.Read(buffer, 0, buffer.Length);
        if (read <= 0) break;

        int count = read / 2;
        var samples = new float[count];
        for (int i = 0; i < count; i++)
            samples[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;

        stream.AcceptWaveform(16000, samples);

        int guard = 0;
        while (recognizer.IsReady(stream) && guard++ < 200)
            recognizer.Decode(stream);

        chunks++;
        var text = recognizer.GetResult(stream).Text;
        if (text != last)
        {
            Console.WriteLine($"  块{chunks,3} ({chunks * 0.1:F1}s) → {text}");
            last = text;
        }
    }

    stream.InputFinished();
    int g2 = 0;
    while (recognizer.IsReady(stream) && g2++ < 500)
        recognizer.Decode(stream);

    var final = recognizer.GetResult(stream).Text;
    Console.WriteLine();
    Console.WriteLine($"共 {chunks} 块，耗时 {sw.ElapsedMilliseconds} ms");
    Console.WriteLine($"最终结果：「{final}」");
}

/// <summary>
/// 非流式识别（SenseVoice / Paraformer）：整段喂进去，一次解码。
/// 这是"按住说话→松手出字"真正需要的路径——不需要边说边出字。
/// </summary>
static void OfflineDecode(string modelDir, string wavPath, string language)
{
    var config = new SherpaOnnx.OfflineRecognizerConfig();
    config.FeatConfig.SampleRate = 16000;
    config.FeatConfig.FeatureDim = 80;
    config.ModelConfig.SenseVoice.Model = Path.Combine(modelDir, "model.int8.onnx");
    config.ModelConfig.SenseVoice.Language = language;
    config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
    config.ModelConfig.Tokens = Path.Combine(modelDir, "tokens.txt");
    config.ModelConfig.NumThreads = 2;
    config.ModelConfig.Provider = "cpu";
    config.ModelConfig.Debug = 0;

    var loadSw = System.Diagnostics.Stopwatch.StartNew();
    using var recognizer = new SherpaOnnx.OfflineRecognizer(config);
    loadSw.Stop();
    Console.WriteLine($"模型加载 {loadSw.ElapsedMilliseconds} ms");

    using var reader = new WaveFileReader(wavPath);
    var fmt = reader.WaveFormat;
    Console.WriteLine($"wav: {fmt.SampleRate}Hz {fmt.BitsPerSample}bit {fmt.Channels}ch  {reader.TotalTime.TotalSeconds:F1}s");

    using var pcm = new WaveFormatConversionStream(new WaveFormat(16000, 16, 1), reader);
    var ms = new MemoryStream();
    pcm.CopyTo(ms);
    var raw = ms.ToArray();

    int count = raw.Length / 2;
    var samples = new float[count];
    for (int i = 0; i < count; i++)
        samples[i] = BitConverter.ToInt16(raw, i * 2) / 32768f;

    var sw = System.Diagnostics.Stopwatch.StartNew();
    using var stream = recognizer.CreateStream();
    stream.AcceptWaveform(16000, samples);
    recognizer.Decode(stream);
    var text = stream.Result.Text;
    sw.Stop();

    Console.WriteLine($"解码 {sw.ElapsedMilliseconds} ms（{count / 16000.0:F2}s 音频，{count / 16000.0 / (sw.ElapsedMilliseconds / 1000.0):F1} 倍实时）");
    Console.WriteLine($"结果：「{text}」");
}

static void ListOutputs()
{
    int count = WaveOut.DeviceCount;
    Console.WriteLine($"扬声器设备数: {count}");
    for (int i = 0; i < count; i++)
    {
        var caps = WaveOut.GetCapabilities(i);
        Console.WriteLine($"[{i}] {caps.ProductName}");
    }
}

static void Play(int device, string path)
{
    using var reader = new AudioFileReader(path);
    using var output = new WaveOutEvent { DeviceNumber = device };
    output.Init(reader);
    output.Play();
    while (output.PlaybackState == PlaybackState.Playing)
        Thread.Sleep(80);
    Console.WriteLine("播放完成");
}

static void Loop(int recDevice, int outDevice, string wav, double seconds)
{
    int callbacks = 0;
    long bytes = 0;
    int peak = 0;
    double sumSq = 0;
    long sampleCount = 0;

    using var mic = new WaveInEvent
    {
        DeviceNumber = recDevice,
        WaveFormat = new WaveFormat(16000, 16, 1),
        BufferMilliseconds = 100,
        NumberOfBuffers = 3
    };

    mic.DataAvailable += (_, e) =>
    {
        callbacks++;
        bytes += e.BytesRecorded;
        for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
        {
            short s = BitConverter.ToInt16(e.Buffer, i);
            int a = Math.Abs((int)s);
            if (a > peak) peak = a;
            sumSq += (double)s * s;
            sampleCount++;
        }
    };

    Console.WriteLine($"录音设备 [{recDevice}] {WaveInEvent.GetCapabilities(recDevice).ProductName}");
    Console.WriteLine($"扬声器   [{outDevice}] {WaveOut.GetCapabilities(outDevice).ProductName}");

    mic.StartRecording();

    using var reader = new AudioFileReader(wav);
    using var output = new WaveOutEvent { DeviceNumber = outDevice };
    output.Init(reader);
    output.Play();

    Thread.Sleep((int)(seconds * 1000));

    mic.StopRecording();
    output.Stop();
    Thread.Sleep(200);

    double rms = sampleCount > 0 ? Math.Sqrt(sumSq / sampleCount) : 0;
    Console.WriteLine($"回调={callbacks} 字节={bytes} 采样={sampleCount / 16000.0:F2}s 峰值={peak} RMS={rms:F1}");
    Console.WriteLine(peak > 800 ? "麦克风听到了外放声音" : "麦克风没听到（外放音量太小或设备不对）");
}

static void ScanInputs()
{
    int count = WaveInEvent.DeviceCount;
    Console.WriteLine($"录音设备数: {count}");
    Console.WriteLine();

    for (int i = 0; i < count; i++)
    {
        var caps = WaveInEvent.GetCapabilities(i);
        Console.WriteLine($"[{i}] {caps.ProductName}  channels={caps.Channels}");
    }
    Console.WriteLine();

    foreach (int dev in Enumerable.Range(-1, count + 1))
    {
        string label = dev < 0 ? "默认设备(WAVE_MAPPER)" : $"[{dev}] {WaveInEvent.GetCapabilities(dev).ProductName}";
        Console.Write($"{label,-45} ");

        try
        {
            int callbacks = 0;
            long bytes = 0;
            int peak = 0;
            double sumSq = 0;
            long sampleCount = 0;

            using var mic = new WaveInEvent
            {
                DeviceNumber = dev,
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 3
            };

            mic.DataAvailable += (_, e) =>
            {
                callbacks++;
                bytes += e.BytesRecorded;
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    short s = BitConverter.ToInt16(e.Buffer, i);
                    int a = Math.Abs((int)s);
                    if (a > peak) peak = a;
                    sumSq += (double)s * s;
                    sampleCount++;
                }
            };

            mic.StartRecording();
            Thread.Sleep(1200);
            mic.StopRecording();
            Thread.Sleep(150);

            double rms = sampleCount > 0 ? Math.Sqrt(sumSq / sampleCount) : 0;
            Console.WriteLine($"回调={callbacks,-4} 字节={bytes,-7} 峰值={peak,-6} RMS={rms,-7:F0} {(peak > 50 ? "有声音" : "静音")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"打开失败: {ex.GetType().Name} {ex.Message}");
        }
    }
}

/// <summary>
/// 读每个端点的音量与静音状态。"麦克风采不到人声"最常见的原因就写在这两个数里：
/// 录音音量被拉到 0、或者设备被静音。逐设备扫描看不出来——打开是成功的，流也照常有。
/// </summary>
static void ListVolumes()
{
    using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();

    foreach (var flow in new[] { NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DataFlow.Render })
    {
        Console.WriteLine($"===== {flow} =====");
        try
        {
            var coll = en.EnumerateAudioEndPoints(flow, NAudio.CoreAudioApi.DeviceState.Active);
            foreach (var d in coll)
            {
                try
                {
                    var v = d.AudioEndpointVolume;
                    string mute = v.Mute ? "【静音】" : "";
                    Console.WriteLine($"  {d.FriendlyName}");
                    Console.WriteLine($"     音量 {v.MasterVolumeLevelScalar * 100,5:F1}%   {v.MasterVolumeLevel,6:F2} dB  {mute}");
                    var chans = v.Channels;
                    for (int i = 0; i < chans.Count; i++)
                        Console.WriteLine($"     ch{i}  {chans[i].VolumeLevelScalar * 100,5:F1}%");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  {d.FriendlyName}  读音量失败: {ex.Message}");
                }
                finally { try { d.Dispose(); } catch { } }
            }
        }
        catch (Exception ex) { Console.WriteLine("  枚举失败: " + ex.Message); }
    }
}

/// <summary>
/// 实时电平表。每秒打印一次峰值，让用户对着麦克风说话，直接看数字跳不跳。
/// 这是判断"人声有没有真的进麦克风"的唯一可靠办法——波形浮窗画的是真实电平，
/// 但几十分贝的底噪也画得出形状，看起来"有波形"其实什么都没收到。
/// </summary>
static void Meter(int seconds)
{
    using var mic = new WaveInEvent
    {
        DeviceNumber = -1,
        WaveFormat = new WaveFormat(16000, 16, 1),
        BufferMilliseconds = 100
    };

    int peak = 0;
    mic.DataAvailable += (_, e) =>
    {
        for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
        {
            int a = Math.Abs((int)BitConverter.ToInt16(e.Buffer, i));
            if (a > peak) Interlocked.Exchange(ref peak, a);
        }
    };

    Console.WriteLine($"默认设备，连续 {seconds} 秒，每秒一个峰值。现在开始说话：");
    mic.StartRecording();

    for (int s = 1; s <= seconds; s++)
    {
        Thread.Sleep(1000);
        int p = Interlocked.Exchange(ref peak, 0);
        int bar = Math.Min(60, p / 100);
        Console.WriteLine($"  {s,2}s  峰值 {p,6}  {new string('#', bar)}");
    }

    mic.StopRecording();
    Thread.Sleep(150);
}

/// <summary>setvol render|cap 名字片段 百分比 —— 临时改端点音量，测完记得改回来。</summary>
static void SetVol(string flowName, string match, float percent)
{
    var flow = flowName.StartsWith("r", StringComparison.OrdinalIgnoreCase)
        ? NAudio.CoreAudioApi.DataFlow.Render
        : NAudio.CoreAudioApi.DataFlow.Capture;

    using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
    var coll = en.EnumerateAudioEndPoints(flow, NAudio.CoreAudioApi.DeviceState.Active);
    foreach (var d in coll)
    {
        try
        {
            if (d.FriendlyName.Contains(match, StringComparison.OrdinalIgnoreCase))
            {
                d.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(percent / 100f, 0f, 1f);
                Console.WriteLine($"{d.FriendlyName} → {percent:F0}%");
            }
        }
        catch (Exception ex) { Console.WriteLine("改失败: " + ex.Message); }
        finally { try { d.Dispose(); } catch { } }
    }
}

/// <summary>
/// 用原生立体声打开麦克风阵列，分别统计左右声道与"相加混单"的峰值。
///
/// 为什么必须分开看：麦克风阵列的两路经常是差分结构（前后向抵消做指向性）。
/// WinMM 在按 16k 单声道打开时会把两路直接相加，相位相反就是互相抵消 ——
/// 表现为"设备能开、回调正常、有波形、但人声只剩底噪"，
/// 而且从代码上完全看不出错，因为每一步都成功。
/// </summary>
static void StereoProbe(int devIndex, int rate, int seconds)
{
    var fmt = new WaveFormat(rate, 16, 2);
    using var mic = new WaveInEvent { DeviceNumber = devIndex, WaveFormat = fmt, BufferMilliseconds = 100 };

    int pL = 0, pR = 0, pSum = 0, pDiff = 0;
    long n = 0, sumSqL = 0, sumSqR = 0;

    mic.DataAvailable += (_, e) =>
    {
        int c = 0;
        for (int i = 0; i + 3 < e.BytesRecorded; i += 4)
        {
            short l = BitConverter.ToInt16(e.Buffer, i);
            short r = BitConverter.ToInt16(e.Buffer, i + 2);
            int al = Math.Abs((int)l), ar = Math.Abs((int)r);
            if (al > pL) pL = al;
            if (ar > pR) pR = ar;
            int mix = (l + r) / 2;
            int sub = (l - r) / 2;
            if (Math.Abs(mix) > pSum) pSum = Math.Abs(mix);
            if (Math.Abs(sub) > pDiff) pDiff = Math.Abs(sub);
            sumSqL += (long)l * l;
            sumSqR += (long)r * r;
            c++;
        }
        n += c;
    };

    mic.StartRecording();
    Thread.Sleep(seconds * 1000);
    mic.StopRecording();
    Thread.Sleep(200);

    double rmsL = n > 0 ? Math.Sqrt((double)sumSqL / n) : 0;
    double rmsR = n > 0 ? Math.Sqrt((double)sumSqR / n) : 0;
    // 相关系数：接近 -1 就是相位相反，相加必抵消
    double corr = (rmsL > 0 && rmsR > 0) ? (pSum - pDiff) / (double)Math.Max(pSum, pDiff) : 0;

    Console.WriteLine($"设备 [{devIndex}] @ {rate}Hz 立体声，{seconds}s");
    Console.WriteLine($"  左声道 峰值={pL,-6} RMS={rmsL,-7:F0}");
    Console.WriteLine($"  右声道 峰值={pR,-6} RMS={rmsR,-7:F0}");
    Console.WriteLine($"  相加混单 峰值={pSum,-6}");
    Console.WriteLine($"  相减    峰值={pDiff,-6}");
    Console.WriteLine($"  → 相加/相减 = {(pDiff > 0 ? (double)pSum / pDiff : 0):F2}  {(pDiff > pSum * 2 ? "【高度疑似相位相反：相加会抵消】" : "")}");
}

/// <summary>
/// 打印 Windows 两套默认设备的差别。
///
/// 关键点：CoreAudio 的"默认设备"分两个角色——Multimedia（多媒体）和 Communications（通信）。
/// 播放音乐、看视频用前者；语音通话、会议、语音输入用后者。
/// 远程软件装上后会把自己注册的虚拟麦克风设成 Communications 默认，
/// 所以通话类应用（微信、钉钉、WorkBuddy 的语音）能直接收到远端人声，
/// 而只读 Multimedia 的程序拿到的还是板载麦克风。
/// </summary>
static void Defaults()
{
    using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();

    foreach (var flow in new[] { NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DataFlow.Render })
    {
        Console.WriteLine($"===== {flow} =====");
        foreach (var role in new[] { NAudio.CoreAudioApi.Role.Multimedia, NAudio.CoreAudioApi.Role.Communications })
        {
            try
            {
                using var d = en.GetDefaultAudioEndpoint(flow, role);
                Console.WriteLine($"  {role,-16} {d.FriendlyName}");
            }
            catch (Exception ex) { Console.WriteLine($"  {role,-16} 读取失败: {ex.Message}"); }
        }

        // WAVE_MAPPER 走的是 WinMM，和 CoreAudio 是两套接口，默认设备不一定同步
        if (flow == NAudio.CoreAudioApi.DataFlow.Capture)
        {
            int n = WaveInEvent.DeviceCount;
            string mapper = "(未知)";
            try { mapper = WaveInEvent.GetCapabilities(0).ProductName; } catch { }
            Console.WriteLine($"  WAVE_MAPPER(-1)  {mapper}");
        }
    }
}
