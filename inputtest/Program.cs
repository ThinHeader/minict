using SherpaOnnx;

// 验证 sherpa-onnx 中文流式模型能否真正出字。
// 枚举/加载成功不代表能识别，必须喂真实音频跑一遍。

var dir = @"E:\workbuddy\2026-12-02-08-05-46\minict\models\zh-streaming";
var wav = Path.Combine(dir, "test-0.wav");

if (!File.Exists(wav))
{
    Console.WriteLine("缺少测试音频: " + wav);
    return;
}

var config = new OnlineRecognizerConfig();
config.FeatConfig.SampleRate = 16000;
config.FeatConfig.FeatureDim = 80;

config.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder-epoch-99-avg-1.onnx");
config.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder-epoch-99-avg-1.onnx");
config.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner-epoch-99-avg-1.onnx");
config.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
config.ModelConfig.NumThreads = 2;
config.ModelConfig.Provider = "cpu";
config.ModelConfig.Debug = 0;

config.DecodingMethod = "greedy_search";
config.EnableEndpoint = 1;
config.Rule1MinTrailingSilence = 2.4f;
config.Rule2MinTrailingSilence = 1.2f;
config.Rule3MinUtteranceLength = 20f;

Console.WriteLine("加载模型…");
var sw = System.Diagnostics.Stopwatch.StartNew();
var recognizer = new OnlineRecognizer(config);
Console.WriteLine($"加载完成 {sw.ElapsedMilliseconds} ms");

var stream = recognizer.CreateStream();

// 读 WAV，取 PCM16 数据
var (sampleRate, samples) = ReadWav(wav);
Console.WriteLine($"音频: {sampleRate} Hz, {samples.Length} 采样, {samples.Length / (float)sampleRate:F1} 秒");

sw.Restart();
stream.AcceptWaveform(sampleRate, samples);
stream.InputFinished();

// 流式模型必须自己驱动解码循环，AcceptWaveform 只是把音频塞进缓冲
while (recognizer.IsReady(stream))
    recognizer.Decode(stream);

var result = recognizer.GetResult(stream);
Console.WriteLine($"识别结果: 「{result.Text}」");
Console.WriteLine($"解码耗时: {sw.ElapsedMilliseconds} ms");

recognizer.Dispose();

static (int, float[]) ReadWav(string path)
{
    using var fs = File.OpenRead(path);
    using var br = new BinaryReader(fs);

    br.ReadChars(4); // RIFF
    br.ReadInt32();  // size
    br.ReadChars(4); // WAVE

    int sampleRate = 16000;
    short channels = 1;
    short bits = 16;
    byte[]? data = null;

    while (fs.Position < fs.Length - 8)
    {
        var id = new string(br.ReadChars(4));
        int size = br.ReadInt32();

        if (id == "fmt ")
        {
            var fmt = br.ReadBytes(size);
            channels = BitConverter.ToInt16(fmt, 2);
            sampleRate = BitConverter.ToInt32(fmt, 4);
            bits = BitConverter.ToInt16(fmt, 14);
        }
        else if (id == "data")
        {
            data = br.ReadBytes(size);
        }
        else
        {
            br.ReadBytes(size);
        }
    }

    data ??= Array.Empty<byte>();

    // 转 float
    var samples = new float[data.Length / 2];
    for (int i = 0; i < samples.Length; i++)
        samples[i] = BitConverter.ToInt16(data, i * 2) / 32768f;

    // 立体声下混
    if (channels == 2)
    {
        var mono = new float[samples.Length / 2];
        for (int i = 0; i < mono.Length; i++)
            mono[i] = (samples[i * 2] + samples[i * 2 + 1]) / 2f;
        samples = mono;
    }

    return (sampleRate, samples);
}
