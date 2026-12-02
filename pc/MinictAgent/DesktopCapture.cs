using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MinictAgent;

/// <summary>
/// 直接把屏幕 BitBlt / StretchBlt 进一块 DIB 内存，编码时再用 <see cref="Bitmap"/>
/// 零拷贝包一层。
///
/// 为什么要绕开 GDI+：
///   原来的写法是 CopyFromScreen 到 1920×1080 的 Bitmap，再用 Graphics.DrawImage
///   缩到 1600。实测抓屏 50ms + 缩放 84ms + 编码 6ms = 140ms，只有 7fps。
///   缩放比编码贵十倍，因为 GDI+ 的 HighQualityBilinear 是纯 CPU 逐像素跑的。
///   GDI 的 StretchBlt 在驱动层做采样，把「抓屏」和「缩放」合成一次操作，
///   少的正是那 84ms。
/// </summary>
internal sealed class DesktopCapture : IDisposable
{
    private const uint SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;
    private const int DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        // 32bpp 不需要调色板，但结构体不能短——API 按 sizeof 读
        public int bmiColors0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hDc, ref BITMAPINFO pbmi,
        uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h,
        IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hDc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hDc, int x, int y, out POINT prev);

    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldObj;
    private IntPtr _bits;
    private Bitmap? _wrap;
    private int _w;
    private int _h;
    private int _stride;

    /// <summary>DIB 当前尺寸。调用方据此判断需不需要重建。</summary>
    public int Width => _w;
    public int Height => _h;

    /// <summary>最近一次抓屏耗时（只含 GDI 那一步）。</summary>
    public long LastGrabMs { get; private set; }

    /// <summary>
    /// 抓一帧进内存。dstW/dstH 是目标像素尺寸，srcW/srcH 是屏幕尺寸。
    /// 两者相等时走 BitBlt（不重采样，最清晰也最快），否则一次 StretchBlt 搞定缩放。
    /// </summary>
    public bool Grab(int srcW, int srcH, int dstW, int dstH, out Bitmap bitmap)
    {
        bitmap = null!;
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            return false;

        if (_w != dstW || _h != dstH)
            Allocate(dstW, dstH);

        var sw = Stopwatch.StartNew();
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;

        try
        {
            bool ok;
            if (dstW == srcW && dstH == srcH)
            {
                ok = BitBlt(_memDc, 0, 0, dstW, dstH, screenDc, 0, 0, SRCCOPY);
            }
            else
            {
                // HALFTONE 是 GDI 里唯一做插值采样的模式，其它模式都是取最近邻，
                // 缩小时汉字笔画会断。切模式前必须重置笔刷原点，否则会出现斜纹。
                SetStretchBltMode(_memDc, HALFTONE);
                SetBrushOrgEx(_memDc, 0, 0, out _);
                ok = StretchBlt(_memDc, 0, 0, dstW, dstH, screenDc, 0, 0, srcW, srcH, SRCCOPY);
            }

            LastGrabMs = sw.ElapsedMilliseconds;
            if (!ok) return false;

            bitmap = _wrap!;
            return true;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void Allocate(int w, int h)
    {
        Release();

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                // 负高度 = 自上而下的 DIB（第一行在最低地址）。
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
                biSizeImage = 0
            },
            bmiColors0 = 0
        };

        _memDc = CreateCompatibleDC(IntPtr.Zero);
        _dib = CreateDIBSection(_memDc, ref bmi, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero || _bits == IntPtr.Zero)
            throw new InvalidOperationException("CreateDIBSection 失败");

        _oldObj = SelectObject(_memDc, _dib);
        _w = w;
        _h = h;
        // 正 stride = 自上而下，正好对上负高度 DIB 的内存布局。
        // 千万别写成负数：GDI+ 的 JPEG 编码器拿负 stride 的 Bitmap 去 Save
        // 会直接 AccessViolation，崩进程而不是抛异常。
        _stride = w * 4;

        // 零拷贝：Bitmap 直接读 DIB 内存，编码时不再复制一份 8MB。
        _wrap = new Bitmap(w, h, _stride, PixelFormat.Format32bppRgb, _bits);
    }

    private void Release()
    {
        _wrap?.Dispose();
        _wrap = null;

        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero) SelectObject(_memDc, _oldObj);
            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
            _oldObj = IntPtr.Zero;
        }

        if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }

        _bits = IntPtr.Zero;
        _w = 0;
        _h = 0;
    }

    public void Dispose() => Release();
}
