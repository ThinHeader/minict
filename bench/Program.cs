using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// 缩放性能对比：清晰度和帧率不能靠猜，把几种画法放在同一台机器上量。
internal static class Bench
{
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h,
        IntPtr hdcSrc, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi,
        uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    private const uint SRCCOPY = 0x00CC0020;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    public static void Main()
    {
        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        Console.WriteLine($"screen = {w}x{h}");

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(0, 0, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

        var jpg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        // 目标尺寸候选
        int[][] targets = { new[] { 1600, 900 }, new[] { 1440, 810 }, new[] { 1280, 720 } };

        foreach (var t in targets)
        {
            int tw = t[0], th = t[1];
            Console.WriteLine();
            Console.WriteLine($"--- 目标 {tw}x{th} ---");

            Measure($"GDI+ Bilinear/Half          ", () => ScaleGdi(bmp, tw, th, InterpolationMode.Bilinear, PixelOffsetMode.Half));
            Measure($"GDI+ HQ-Bilinear/Half       ", () => ScaleGdi(bmp, tw, th, InterpolationMode.HighQualityBilinear, PixelOffsetMode.Half));
            Measure($"GDI+ Bilinear/HQ            ", () => ScaleGdi(bmp, tw, th, InterpolationMode.Bilinear, PixelOffsetMode.HighQuality));
            Measure($"GDI+ HQ-Bilinear/HQ         ", () => ScaleGdi(bmp, tw, th, InterpolationMode.HighQualityBilinear, PixelOffsetMode.HighQuality));
            Measure($"GDI+ NearestNeighbor        ", () => ScaleGdi(bmp, tw, th, InterpolationMode.NearestNeighbor, PixelOffsetMode.Half));

            // 先做 2x 整数降采样，再用 Bilinear 微调：预滤波能压掉锯齿，代价只有一次 1/4 面积拷贝
            Measure($"Box2x + Bilinear            ", () => ScaleBoxThenGdi(bmp, tw, th));

            foreach (int q in new[] { 74, 60 })
                Measure($"JPEG q{q} @ {tw}x{th}          ", () => EncodeJpeg(ScaleGdi(bmp, tw, th, InterpolationMode.HighQualityBilinear, PixelOffsetMode.Half), jpg, q));
        }

        Console.WriteLine();
        Console.WriteLine("--- 不缩放，直接编 1920x1080 ---");
        foreach (int q in new[] { 74, 60 })
            Measure($"JPEG q{q} @ 1920x1080        ", () => EncodeJpeg(bmp, jpg, q));

        // 关键对照：同样的尺寸，24bpp 和 32bpp 的编码耗时差多少
        Console.WriteLine();
        Console.WriteLine("--- 像素格式对 JPEG 编码的影响 ---");
        foreach (var t in targets)
        {
            int tw = t[0], th = t[1];
            var b24 = ToFormat(ScaleGdi(bmp, tw, th, InterpolationMode.Bilinear, PixelOffsetMode.Half), PixelFormat.Format24bppRgb);
            var b32 = ToFormat(ScaleGdi(bmp, tw, th, InterpolationMode.Bilinear, PixelOffsetMode.Half), PixelFormat.Format32bppRgb);
            Measure($"24bpp encode {tw}x{th}      ", () => EncodeJpeg(b24, jpg, 74));
            Measure($"32bpp encode {tw}x{th}      ", () => EncodeJpeg(b32, jpg, 74));
        }

        Console.WriteLine();
        Console.WriteLine("--- 缩放到 24bpp vs 32bpp 的耗时 ---");
        foreach (var fmt in new[] { PixelFormat.Format24bppRgb, PixelFormat.Format32bppRgb })
        {
            foreach (var t in targets)
            {
                int tw = t[0], th = t[1];
                Measure($"Bilinear->{fmt.ToString().Replace("Format", "")} {tw}x{th}", () => ScaleToFormat(bmp, tw, th, fmt));
            }
        }
    }

    private static Bitmap ToFormat(Bitmap src, PixelFormat fmt)
    {
        if (src.PixelFormat == fmt) return src;
        var dst = new Bitmap(src.Width, src.Height, fmt);
        dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using var g = Graphics.FromImage(dst);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImageUnscaled(src, 0, 0);
        src.Dispose();
        return dst;
    }

    private static Bitmap ScaleToFormat(Bitmap src, int tw, int th, PixelFormat fmt)
    {
        var dst = new Bitmap(tw, th, fmt);
        dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.DrawImage(src, new Rectangle(0, 0, tw, th), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        return dst;
    }

    private static void Measure(string name, Action action)
    {
        action();
        var sw = Stopwatch.StartNew();
        int n = 6;
        for (int i = 0; i < n; i++) action();
        sw.Stop();
        Console.WriteLine($"{name}: {sw.Elapsed.TotalMilliseconds / n:F1} ms");
    }

    private static Bitmap ScaleGdi(Bitmap src, int tw, int th, InterpolationMode mode, PixelOffsetMode offset)
    {
        var dst = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
        dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = mode;
        g.PixelOffsetMode = offset;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighSpeed;
        g.DrawImage(src, new Rectangle(0, 0, tw, th), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        return dst;
    }

    /// <summary>先 2x 面积平均降采样，把高频细节压掉，再用 Bilinear 缩到目标。</summary>
    private static Bitmap ScaleBoxThenGdi(Bitmap src, int tw, int th)
    {
        int hw = src.Width / 2;
        int hh = src.Height / 2;

        var half = new Bitmap(hw, hh, PixelFormat.Format24bppRgb);
        half.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using (var g = Graphics.FromImage(half))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(src, new Rectangle(0, 0, hw, hh), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel);
        }

        var dst = new Bitmap(tw, th, PixelFormat.Format24bppRgb);
        dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
        using (var g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(half, new Rectangle(0, 0, tw, th), 0, 0, hw, hh, GraphicsUnit.Pixel);
        }
        half.Dispose();
        return dst;
    }

    private static void EncodeJpeg(Bitmap bmp, ImageCodecInfo jpg, int quality)
    {
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        using var ms = new MemoryStream();
        bmp.Save(ms, jpg, ep);
    }
}
