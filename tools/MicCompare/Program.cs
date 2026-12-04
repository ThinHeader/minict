using MinictAgent;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SherpaOnnx;

// 同一支麦克风、同一句话，分别走两条采集路径，看峰值和识别结果差多少：
//   A. WaveInEvent（MME）—— MinictAgent 现在用的路径，只能要 16k 单声道
//   B. WasapiCapture（共享模式）—— 拿设备原生格式，再用生产代码的转换器降到 16k
// 顺便把 A 做一次电平归一化再识别，用来区分"音量不够"和"音质不行"。

const int Rate = 16000;
const int Secs = 5;
const string Sentence = "我们家的猫今天又把桌上的水杯碰倒了，真是拿它没办法。";

var modelDir = Path.Combine(AppContext.BaseDirectory, "models", "sense-voice");

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("加载 SenseVoice…");

var cfg = new OfflineRecognizerConfig();
cfg.FeatConfig.SampleRate = Rate;
cfg.FeatConfig.FeatureDim = 80;
cfg.ModelConfig.SenseVoice.Model = Path.Combine(modelDir, "model.int8.onnx");
cfg.ModelConfig.SenseVoice.Language = "auto";
cfg.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
cfg.ModelConfig.Tokens = Path.Combine(modelDir, "tokens.txt");
cfg.ModelConfig.NumThreads = 2;
cfg.ModelConfig.Provider = "cpu";

var rec = new OfflineRecognizer(cfg);
Console.WriteLine("模型就绪");

// ——— 找设备 ———
Console.WriteLine("\nMME 录音设备：");
int mmeDev = -1;
string mmeName = "";

for (int i = 0; i < WaveInEvent.DeviceCount; i++)
{
    string n;
    try { n = (WaveInEvent.GetCapabilities(i).ProductName ?? "").Trim(); }
    catch { n = $"设备 {i}"; }

    Console.WriteLine($"  [{i}] {n}");
    if (mmeDev < 0 && n.Contains("Realtek", StringComparison.OrdinalIgnoreCase))
    {
        mmeDev = i;
        mmeName = n;
    }
}

if (mmeDev < 0 && WaveInEvent.DeviceCount > 0)
{
    mmeDev = 0;
    mmeName = (WaveInEvent.GetCapabilities(0).ProductName ?? "").Trim();
}

if (mmeDev < 0)
{
    Console.WriteLine("找不到任何 MME 录音设备");
    return 1;
}

Console.WriteLine($"\n选用：MME[{mmeDev}] {mmeName}");

using var en = new MMDeviceEnumerator();
using var wasapiDev = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
Console.WriteLine($"WASAPI 默认录音端点：{wasapiDev.FriendlyName}");

// ——— 采集 ———
// env 模式：不说话，只采环境音，用来单独比较两条路径的增益差
bool envOnly = args.Contains("env", StringComparer.OrdinalIgnoreCase);

if (envOnly)
{
    Console.WriteLine($"\n环境音模式：不说话，各采 {Secs} 秒，看两路的底噪电平");
    Countdown();
}
else
{
    Console.WriteLine($"\n请念这一句（{Secs} 秒）：");
    Console.WriteLine($"  「{Sentence}」");
    Console.WriteLine("\n按回车开始第 1 段：MME / 16k 单声道（程序现在的路径）");
    Console.ReadLine();
    Countdown();
}

var a = RecordMme(mmeDev);

if (!envOnly)
{
    Console.WriteLine("\n按回车开始第 2 段：WASAPI / 设备原生格式（同一句话再说一遍）");
    Console.ReadLine();
    Countdown();
}

float[] b;
string nativeFormat;

using (var cap = new WasapiCapture(wasapiDev))
{
    nativeFormat = $"{cap.WaveFormat.SampleRate}Hz {cap.WaveFormat.Channels}ch {cap.WaveFormat.Encoding}";
    b = RecordWasapi(cap);
}

// ——— 对比 ———
var aNorm = Normalize(a);

Console.WriteLine("\n══ 结果 ══");
Console.WriteLine($"A  MME      峰值={Stats(a).peak,6}  RMS={Stats(a).dbfs,6:F1} dBFS   识别：{Do(a)}");
Console.WriteLine($"A' MME+归一  峰值={Stats(aNorm).peak,6}  RMS={Stats(aNorm).dbfs,6:F1} dBFS   识别：{Do(aNorm)}");
Console.WriteLine($"B  WASAPI   峰值={Stats(b).peak,6}  RMS={Stats(b).dbfs,6:F1} dBFS   识别：{Do(b)}   （原生 {nativeFormat}）");
Console.WriteLine($"\n原文：{Sentence}");

return 0;

// ——————————————————————————————

string Do(float[] pcm)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    using var s = rec.CreateStream();
    s.AcceptWaveform(Rate, pcm);
    rec.Decode(s);
    sw.Stop();
    var text = (s.Result.Text ?? "").Trim();
    return $"「{text}」({sw.ElapsedMilliseconds}ms)";
}

static void Countdown()
{
    for (int i = 3; i > 0; i--)
    {
        Console.Write($"  {i}…");
        Thread.Sleep(700);
    }
    Console.WriteLine(" 开始说话");
}

static float[] RecordMme(int dev)
{
    var buf = new List<short>(Rate * Secs);

    using var wi = new WaveInEvent
    {
        DeviceNumber = dev,
        WaveFormat = new WaveFormat(Rate, 16, 1),
        BufferMilliseconds = 100,
        NumberOfBuffers = 4
    };

    wi.DataAvailable += (_, e) =>
    {
        lock (buf)
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                buf.Add(BitConverter.ToInt16(e.Buffer, i));
    };

    wi.StartRecording();
    Thread.Sleep(Secs * 1000);
    wi.StopRecording();
    Thread.Sleep(200);

    lock (buf) return buf.Select(s => s / 32768f).ToArray();
}

static float[] RecordWasapi(WasapiCapture cap)
{
    var conv = new Pcm16kConverter(cap.WaveFormat);
    var buf = new List<short>(Rate * Secs);

    cap.DataAvailable += (_, e) =>
    {
        var pcm = conv.Convert(e.Buffer, e.BytesRecorded);
        lock (buf)
            for (int i = 0; i + 1 < pcm.Length; i += 2)
                buf.Add(BitConverter.ToInt16(pcm, i));
    };

    cap.StartRecording();
    Thread.Sleep(Secs * 1000);
    cap.StopRecording();
    Thread.Sleep(200);

    lock (buf) return buf.Select(s => s / 32768f).ToArray();
}

static (int peak, double dbfs) Stats(float[] a)
{
    int peak = 0;
    double sum = 0;

    foreach (var s in a)
    {
        int v = (int)(Math.Abs(s) * 32768);
        if (v > peak) peak = v;
        sum += s * s;
    }

    double rms = Math.Sqrt(sum / Math.Max(1, a.Length));
    return (peak, 20 * Math.Log10(Math.Max(rms, 1e-6)));
}

// 把峰值拉到 0.7（约 -3 dBFS），上限 +30 dB，避免把纯静音放大成噪声
static float[] Normalize(float[] a)
{
    int peak = 0;
    foreach (var s in a)
    {
        int v = (int)(Math.Abs(s) * 32768);
        if (v > peak) peak = v;
    }

    if (peak < 50) return a;

    double g = Math.Min(0.7 * 32768 / peak, 31.6);
    return a.Select(x => (float)Math.Clamp(x * g, -1, 1)).ToArray();
}
