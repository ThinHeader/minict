using System.Diagnostics;
using SherpaOnnx;

namespace VoiceBench;

/// <summary>
/// 量一下「松手之后要等多久才出字」到底花在哪。
///
/// 关心三件事：
///   1. 第一次解码是不是特别贵（ONNX Runtime 的 arena 分配、算子首次 JIT）；
///   2. 解码耗时和音频长度是不是线性；
///   3. 线程数从 2 调到 4 能省多少。
///
/// 用合成音频：识别结果没有意义，但计算量和真实语音完全一样（模型是按帧数算的）。
/// </summary>
internal static class Program
{
    private static void Main(string[] args)
    {
        var dir = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "models", "sense-voice"));

        var model = Path.Combine(dir, "model.int8.onnx");
        var tokens = Path.Combine(dir, "tokens.txt");
        if (!File.Exists(model))
        {
            Console.WriteLine("找不到模型：" + model);
            return;
        }

        Console.WriteLine($"模型 {model}");
        Console.WriteLine($"      {new FileInfo(model).Length / 1024 / 1024} MB");
        Console.WriteLine();

        foreach (var threads in new[] { 2, 4 })
        {
            var sw = Stopwatch.StartNew();
            var rec = Build(model, tokens, threads);
            sw.Stop();
            Console.WriteLine($"T  NumThreads={threads}  加载 {sw.ElapsedMilliseconds}ms");

            // 冷启动：第一次 Decode 才真正把算子编译/内存池建起来
            var cold = Stopwatch.StartNew();
            Decode(rec, Noise(0.6));
            cold.Stop();
            Console.WriteLine($"   首次解码（冷）{cold.ElapsedMilliseconds}ms / 0.6s 音频");

            foreach (var secs in new[] { 1.0, 2.0, 3.0, 5.0, 8.0 })
            {
                var run = new List<double>();
                for (int i = 0; i < 3; i++)
                {
                    var audio = Noise(secs);
                    var t = Stopwatch.StartNew();
                    Decode(rec, audio);
                    t.Stop();
                    run.Add(t.Elapsed.TotalMilliseconds);
                }
                Console.WriteLine($"   {secs,4:F1}s 音频  解码 {run.Average(),6:F0}ms   RTF {run.Average() / (secs * 1000),5:F2}");
            }

            rec.Dispose();
            Console.WriteLine();
        }
    }

    private static OfflineRecognizer Build(string model, string tokens, int threads)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.SenseVoice.Model = model;
        config.ModelConfig.SenseVoice.Language = "auto";
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        config.ModelConfig.Tokens = tokens;
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        return new OfflineRecognizer(config);
    }

    private static void Decode(OfflineRecognizer rec, float[] audio)
    {
        using var stream = rec.CreateStream();
        stream.AcceptWaveform(16000, audio);
        rec.Decode(stream);
        _ = stream.Result.Text;
    }

    /// <summary>带包络的噪声：既不是纯静音（会被 VAD 类处理跳过），也不是纯噪声。</summary>
    private static float[] Noise(double seconds)
    {
        int n = (int)(seconds * 16000);
        var rnd = new Random(1234);
        var buf = new float[n];
        for (int i = 0; i < n; i++)
        {
            double env = 0.3 + 0.7 * Math.Abs(Math.Sin(i * 0.0009));
            buf[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.12 * env);
        }
        return buf;
    }
}
