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
