using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MinictAgent;

// H.264 编码器独立基准：抓屏 → 编码 → 落成 Annex B 裸流，交给 Python/PyAV 验解码。
// 用法：H264Bench [帧数] [码率kbps]

int frames = args.Length > 0 ? int.Parse(args[0]) : 90;
int kbps = args.Length > 1 ? int.Parse(args[1]) : 4000;

int w = Screen.PrimaryScreen!.Bounds.Width & ~1;
int h = Screen.PrimaryScreen!.Bounds.Height & ~1;

Console.WriteLine($"屏幕 {w}x{h}，编码 {frames} 帧，目标 {kbps} kbps");

var enc = new H264Encoder { Gop = 60 };
if (!enc.Initialize(w, h, 30, kbps))
{
    Console.WriteLine("!! 编码器初始化失败");
    return 1;
}

var bitmap = new Bitmap(w, h, PixelFormat.Format32bppRgb);
using var g = Graphics.FromImage(bitmap);
g.CopyFromScreen(0, 0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

var pixels = new byte[w * h * 4];
int stride = w * 4;

var outPath = "out.h264";
long total = 0;
int keyframes = 0;
var sizes = new List<int>();
var convertMs = new List<long>();
var encodeMs = new List<long>();

using (var fs = File.Create(outPath))
{
    for (int i = 0; i < frames; i++)
    {
        // 每帧重抓一次，让画面有真实变化（否则全是 P 帧空帧，测不出体积）
        g.CopyFromScreen(0, 0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

        var bd = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int copy = Math.Min(stride, bd.Stride) * h;
            if (bd.Stride == stride)
                Marshal.Copy(bd.Scan0, pixels, 0, pixels.Length);
            else
            {
                for (int row = 0; row < h; row++)
                    Marshal.Copy(bd.Scan0 + row * bd.Stride, pixels, row * stride, stride);
            }
        }
        finally
        {
            bitmap.UnlockBits(bd);
        }

        var nal = enc.Encode(pixels, stride, i * 33);
        if (nal is null || nal.Length == 0)
        {
            if (i < 3) Console.WriteLine($"  第 {i} 帧没有输出：{enc.LastError}");
            continue;
        }

        // 统计关键帧：Annex B 里 NAL type 5 = IDR
        for (int p = 0; p + 4 < nal.Length; p++)
        {
            if (nal[p] == 0 && nal[p + 1] == 0 && nal[p + 2] == 1 && (nal[p + 3] & 0x1F) == 5)
            {
                keyframes++;
                break;
            }
        }

        fs.Write(nal, 0, nal.Length);
        total += nal.Length;
        sizes.Add(nal.Length);
        convertMs.Add(enc.LastConvertMs);
        encodeMs.Add(enc.LastEncodeMs);

        Thread.Sleep(5);
    }
}

static string Stat(List<int> v)
{
    if (v.Count == 0) return "-";
    var s = v.OrderBy(x => x).ToArray();
    return $"p50 {s[s.Length / 2]} / max {s[^1]}";
}

static string StatL(List<long> v)
{
    if (v.Count == 0) return "-";
    var s = v.OrderBy(x => x).ToArray();
    return $"p50 {s[s.Length / 2]}ms / max {s[^1]}ms";
}

Console.WriteLine();
Console.WriteLine($"  输出        {outPath}  {total / 1024.0:F0} KB");
Console.WriteLine($"  每帧        {Stat(sizes)} B");
Console.WriteLine($"  关键帧      {keyframes} 个 / {frames} 帧");
Console.WriteLine($"  BGRA→NV12   {StatL(convertMs)}");
Console.WriteLine($"  H.264 编码  {StatL(encodeMs)}");
Console.WriteLine($"  平均码率    {total * 8.0 / 1000 / (frames / 30.0):F0} kbps（目标 {kbps}）");
return 0;
