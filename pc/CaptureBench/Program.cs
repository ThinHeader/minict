using System.Diagnostics;
using System.Drawing.Imaging;
using MinictAgent;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

// 采集路径对比。
//
// DXGI 只在桌面变化时给帧，静止桌面测不出吞吐，所以这里的做法是：
// 只向 DXGI 要一帧，然后把「GPU → CPU 读回」这一步单独重复跑。
// 读回正是 GDI 慢掉的那 58ms 所在，所以这个数字才是要对比的对象。

internal static class Program
{
    private const int Rounds = 60;

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static readonly EncoderParameters JpegParams = new(1);

    private static void Main(string[] args)
    {

        JpegParams.Param[0] = new EncoderParameter(Encoder.Quality, 74L);

        var screen = Screen.PrimaryScreen!.Bounds;
        int srcW = screen.Width, srcH = screen.Height;
        int dstW = 1600, dstH = (int)Math.Round(1600.0 * srcH / srcW) & ~1;

        Console.WriteLine($"屏幕 {srcW}×{srcH}   逻辑核 {Environment.ProcessorCount}");
        Console.WriteLine();

        if (args.Contains("pump")) { BenchPump(); return; }
        if (args.Contains("count")) { CountDup(); return; }
        if (args.Contains("dc")) { BenchDc(); return; }
        if (args.Contains("sleep")) { BenchSleep(); return; }
        BenchDxgiReadback();
        BenchDxgiFull();
        BenchGdi(srcW, srcH, dstW, dstH);
        BenchScale(dstW, dstH);
        BenchHalf();
        BenchPump();

        Console.WriteLine("JPEG 已写入当前目录 bench-*.jpg");
    }

    // ---- DXGI：只测读回 ----
    private static void BenchDxgiReadback()
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            IDXGIAdapter1? adapter = null;
            IDXGIOutput? output = null;

            for (uint ai = 0; ai < 8 && output is null; ai++)
            {
                if (factory.EnumAdapters1(ai, out var ad).Failure) break;
                for (uint oi = 0; oi < 8; oi++)
                {
                    if (ad.EnumOutputs(oi, out var op).Failure) break;
                    var c = op.Description.DesktopCoordinates;
                    if (c.Left != 0 || c.Top != 0) { op.Dispose(); continue; }
                    adapter = ad;
                    output = op;
                    break;
                }
                if (output is null) ad.Dispose();
            }

            if (adapter is null || output is null)
            {
                Console.WriteLine("D  DXGI —— 找不到主输出");
                Console.WriteLine();
                return;
            }

            using var _a = adapter;
            using var _o = output;
            using var output1 = output.QueryInterface<IDXGIOutput1>();

            var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
            ID3D11Device? device;
            ID3D11DeviceContext? context;
            var dres = D3D11.D3D11CreateDevice(adapter, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport, levels, out device, out context);
            if (dres.Failure || device is null || context is null)
            {
                Console.WriteLine("D  DXGI —— D3D11 设备建不起来：" + dres.Description);
                Console.WriteLine();
                return;
            }

            using var _d = device;
            using var _c = context;

            var dup = output1.DuplicateOutput(device);
            if (dup is null)
            {
                Console.WriteLine("D  DXGI —— DuplicateOutput 返回空（可能被别的投屏/录屏占满 4 路）");
                Console.WriteLine();
                return;
            }
            using var _dup = dup;

            var res = dup.AcquireNextFrame(500, out _, out var resource);
            if (res.Failure)
            {
                Console.WriteLine("D  DXGI —— 首帧获取失败：" + res.Description);
                Console.WriteLine();
                return;
            }

            using var tex = resource.QueryInterface<ID3D11Texture2D>();
            var desc = tex.Description;

            var sdesc = desc;
            sdesc.Usage = ResourceUsage.Staging;
            sdesc.CPUAccessFlags = CpuAccessFlags.Read;
            sdesc.BindFlags = BindFlags.None;
            sdesc.MiscFlags = ResourceOptionFlags.None;
            sdesc.MipLevels = 1;
            sdesc.ArraySize = 1;
            using var staging = device.CreateTexture2D(sdesc);

            int w = (int)desc.Width, h = (int)desc.Height;
            int rowBytes = w * 4;
            var buf = new byte[rowBytes * h];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(buf, System.Runtime.InteropServices.GCHandleType.Pinned);
            using var bmp = new Bitmap(w, h, rowBytes, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());

            var grab = new List<double>();
            var enc = new List<double>();
            var total = new List<double>();
            var stream = new MemoryStream(1024 * 1024);

            // 预热
            for (int i = 0; i < 8; i++)
            {
                context.CopyResource(staging, tex);
                var b0 = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                CopyRows(b0.DataPointer, (int)b0.RowPitch, buf, rowBytes, w, h);
                context.Unmap(staging, 0);
            }

            for (int i = 0; i < Rounds; i++)
            {
                var sw = Stopwatch.StartNew();
                context.CopyResource(staging, tex);
                var box = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                CopyRows(box.DataPointer, (int)box.RowPitch, buf, rowBytes, w, h);
                context.Unmap(staging, 0);
                double tg = sw.Elapsed.TotalMilliseconds;

                sw.Restart();
                stream.SetLength(0);
                bmp.Save(stream, JpegCodec, JpegParams);
                double te = sw.Elapsed.TotalMilliseconds;

                grab.Add(tg);
                enc.Add(te);
                total.Add(tg + te);
            }

            dup.ReleaseFrame();
            File.WriteAllBytes("bench-dxgi.jpg", stream.ToArray());

            Console.WriteLine($"D  DXGI 读回 ({w}×{h})");
            Report(grab, enc, total);
        }
        catch (Exception ex)
        {
            Console.WriteLine("D  DXGI —— 异常：" + ex.GetType().Name + " " + ex.Message);
            Console.WriteLine();
        }
    }

    /// <summary>真实链路：能不能连续拿到帧。桌面静止时这里会大量超时，属正常。</summary>
    private static void BenchDxgiFull()
    {
        using var dup = new DxgiCapture();
        if (!dup.TryInitialize())
        {
            Console.WriteLine("E  DXGI 完整链路 —— 不可用：" + dup.FailReason);
            Console.WriteLine();
            return;
        }

        var sw = Stopwatch.StartNew();
        int ok = 0, miss = 0;
        for (int i = 0; i < 40; i++)
        {
            if (dup.TryGrab(20, false, out _)) ok++;
            else miss++;
        }
        sw.Stop();

        Console.WriteLine($"E  DXGI 完整链路  {dup.Width}×{dup.Height}  拿到 {ok} 帧 / 超时 {miss} 次，耗时 {sw.ElapsedMilliseconds}ms");
        Console.WriteLine();
    }

    private static void BenchGdi(int srcW, int srcH, int dstW, int dstH)
    {
        using var cap = new DesktopCapture();
        var buffer = new MemoryStream(1024 * 1024);

        for (int i = 0; i < 8; i++)
        {
            if (!cap.Grab(srcW, srcH, dstW, dstH, out var b)) continue;
            buffer.SetLength(0);
            b.Save(buffer, JpegCodec, JpegParams);
        }

        var grab = new List<double>();
        var enc = new List<double>();
        var total = new List<double>();

        for (int i = 0; i < Rounds; i++)
        {
            var sw = Stopwatch.StartNew();
            if (!cap.Grab(srcW, srcH, dstW, dstH, out var frame)) continue;
            double tg = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            buffer.SetLength(0);
            frame.Save(buffer, JpegCodec, JpegParams);
            double te = sw.Elapsed.TotalMilliseconds;

            grab.Add(tg);
            enc.Add(te);
            total.Add(tg + te);
        }

        File.WriteAllBytes("bench-gdi-halftone.jpg", buffer.ToArray());

        Console.WriteLine($"G  GDI StretchBlt HALFTONE → {dstW}×{dstH}");
        Report(grab, enc, total);
    }

    /// <summary>半尺寸读回的代价与体积。</summary>
    private static void BenchHalf()
    {
        using var dup = new DxgiCapture();
        if (!dup.TryInitialize()) return;

        var stream = new MemoryStream(1024 * 1024);
        long sizeHalf = 0, sizeFull = 0;

        var t = new List<double>();
        for (int i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            if (!dup.TryGrab(40, true, out var half)) continue;
            t.Add(sw.Elapsed.TotalMilliseconds);
            stream.SetLength(0);
            half.Save(stream, JpegCodec, JpegParams);
            sizeHalf = stream.Length;
            File.WriteAllBytes("bench-dxgi-half.jpg", stream.ToArray());

            if (dup.TryGrab(40, false, out var full))
            {
                stream.SetLength(0);
                full.Save(stream, JpegCodec, JpegParams);
                sizeFull = stream.Length;
                File.WriteAllBytes("bench-dxgi-full.jpg", stream.ToArray());
            }
        }

        if (t.Count > 0)
            Console.WriteLine($"H  半尺寸读回 {t.Average():F1}ms   体积 半 {sizeHalf / 1024}KB / 全 {sizeFull / 1024}KB");
        Console.WriteLine();
    }

    /// <summary>
    /// 真的跑一遍线上那套采集泵，分两段看：静止节拍 和 交互态（有人触屏）节拍。
    /// 交互态每 16ms 敲一次 Kick，模拟 60Hz 的触摸移动。
    /// </summary>
    private static void BenchPump()
    {
        using var source = new ScreenSource(new ScreenSourceOptions());
        using var pump = new FramePump(source);
        var sink = new CountingSink();
        pump.AddSink(sink);
        pump.Start();

        Thread.Sleep(300);
        Console.WriteLine("P  " + source.CaptureMode + "  " + (source.CaptureNote ?? "-"));

        Console.WriteLine("   静止 2 秒（目标 30fps）");
        for (int i = 0; i < 4; i++)
        {
            Thread.Sleep(500);
            Console.WriteLine($"     t={0.5 * (i + 1),4:F1}s  {pump.MeasuredFps,5:F1} fps  单帧 {source.LastFrameCostMs}ms  循环 {pump.LastLoopMs}ms");
        }

        Console.WriteLine("   交互 2 秒（每 16ms 一次 Kick）");
        var kicker = new Thread(() =>
        {
            var until = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < until)
            {
                pump.Kick();
                Thread.Sleep(16);
            }
        }) { IsBackground = true };
        kicker.Start();
        for (int i = 0; i < 4; i++)
        {
            Thread.Sleep(500);
            Console.WriteLine($"     t={0.5 * (i + 1),4:F1}s  {pump.MeasuredFps,5:F1} fps  单帧 {source.LastFrameCostMs}ms  循环 {pump.LastLoopMs}ms");
        }
        kicker.Join();

        Console.WriteLine($"   共发出 {sink.Count} 帧，{source.LevelText}");
        Console.WriteLine();
    }

    /// <summary>
    /// 验证「Sleep 精度把 30fps 打成 22fps」这个判断：
    /// 同一个 13ms 的等待，在默认时钟精度和 timeBeginPeriod(1) 下差多少。
    /// </summary>
    private static void BenchSleep()
    {
        foreach (var precise in new[] { false, true })
        {
            if (precise) TimerResolution.Acquire();
            else TimerResolution.Release();

            var samples = new List<double>();
            for (int i = 0; i < 12; i++)
            {
                var sw = Stopwatch.StartNew();
                Thread.Sleep(13);
                samples.Add(sw.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            Console.WriteLine($"{(precise ? "1ms 精度" : "默认精度"),-10} Sleep(13) 实测 p50 {samples[samples.Count / 2],5:F1}ms  min {samples[0],5:F1}  max {samples[^1],5:F1}");
        }
        TimerResolution.Release();
        Console.WriteLine();
    }

    /// <summary>看这个输出还能开几路 duplication（系统上限 4 路，被投屏/录屏占掉就没了）。</summary>
    private static void CountDup()
    {
        try
        {
            using var f = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint ai = 0; ai < 8; ai++)
            {
                if (f.EnumAdapters1(ai, out var ad).Failure) break;
                using (ad)
                {
                    for (uint oi = 0; oi < 8; oi++)
                    {
                        if (ad.EnumOutputs(oi, out var op).Failure) break;
                        using (op)
                        {
                            var d = op.Description;
                            var c = d.DesktopCoordinates;
                            Console.WriteLine($"  adapter{ai} output{oi} {d.DeviceName} {c.Right - c.Left}x{c.Bottom - c.Top} @({c.Left},{c.Top})");
                        }
                    }
                }
            }
        }
        catch (Exception ex) { Console.WriteLine("枚举失败 " + ex.Message); }

        var keep = new List<DxgiCapture>();
        for (int i = 0; i < 6; i++)
        {
            var c = new DxgiCapture();
            if (c.TryInitialize()) keep.Add(c);
            else { Console.WriteLine($"第 {i + 1} 路失败：{c.FailReason}"); break; }
        }
        Console.WriteLine($"可开 {keep.Count} 路");
        foreach (var c in keep) c.Dispose();
    }

    /// <summary>GDI 兜底到底慢在哪：连续 16 次原生 BitBlt，看是不是被刷新周期卡住。</summary>
    private static void BenchDc()
    {
        var b = Screen.PrimaryScreen!.Bounds;
        using var cap = new DesktopCapture();
        cap.Grab(b.Width, b.Height, b.Width, b.Height, out _);

        var samples = new List<string>();
        for (int i = 0; i < 16; i++)
        {
            var sw = Stopwatch.StartNew();
            cap.Grab(b.Width, b.Height, b.Width, b.Height, out _);
            samples.Add(sw.Elapsed.TotalMilliseconds.ToString("F0"));
        }
        Console.WriteLine("原生 BitBlt 连续 16 次（ms）：" + string.Join(" ", samples));
        Console.WriteLine();
    }

    private sealed class CountingSink : IFrameSink
    {
        private int _count;
        public int Count => _count;
        public void PostFrame(byte[] jpeg) => Interlocked.Increment(ref _count);
    }

    // 缩放路线：DXGI 拿到的是原始分辨率，降档时要缩小，这里比一下各种缩放的代价
    private static void BenchScale(int dstW, int dstH)
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        int srcW = screen.Width, srcH = screen.Height;

        using var src = new Bitmap(srcW, srcH, PixelFormat.Format32bppRgb);
        using var sg = Graphics.FromImage(src);
        sg.CopyFromScreen(0, 0, 0, 0, new Size(srcW, srcH), CopyPixelOperation.SourceCopy);

        using var dst = new Bitmap(dstW, dstH, PixelFormat.Format32bppRgb);
        using var dg = Graphics.FromImage(dst);
        dg.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        dg.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;

        foreach (var mode in new[]
                 {
                     System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear,
                     System.Drawing.Drawing2D.InterpolationMode.Bilinear,
                     System.Drawing.Drawing2D.InterpolationMode.Low,
                 })
        {
            dg.InterpolationMode = mode;
            var ms = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                var sw = Stopwatch.StartNew();
                dg.DrawImage(src, new Rectangle(0, 0, dstW, dstH), 0, 0, srcW, srcH, GraphicsUnit.Pixel);
                ms.Add(sw.Elapsed.TotalMilliseconds);
            }
            Console.WriteLine($"S  缩放 1920→{dstW} {mode,-22} {ms.Average(),6:F1}ms");
        }
        Console.WriteLine();
    }

    private static unsafe void CopyRows(IntPtr src, int rowPitch, byte[] dst, int dstStride, int w, int h)
    {
        int rowBytes = w * 4;
        fixed (byte* d = dst)
        {
            byte* s = (byte*)src;
            if (rowPitch == rowBytes)
            {
                Buffer.MemoryCopy(s, d, (long)rowBytes * h, (long)rowBytes * h);
            }
            else
            {
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(s + (long)y * rowPitch, d + (long)y * dstStride, rowBytes, rowBytes);
            }
        }
    }

    private static void Report(List<double> grab, List<double> enc, List<double> total)
    {
        if (grab.Count == 0)
        {
            Console.WriteLine("   没有采到帧");
            Console.WriteLine();
            return;
        }

        Console.WriteLine($"   grab   {grab.Average(),7:F1}ms  p50 {Pct(grab, 50),6:F1}  p95 {Pct(grab, 95),6:F1}");
        Console.WriteLine($"   encode {enc.Average(),7:F1}ms  p50 {Pct(enc, 50),6:F1}  p95 {Pct(enc, 95),6:F1}");
        Console.WriteLine($"   合计   {total.Average(),7:F1}ms   → 上限 {1000 / Math.Max(0.1, total.Average()):F1} fps");
        Console.WriteLine();
    }

    private static double Pct(List<double> values, int percent)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int idx = Math.Clamp((int)Math.Round((percent / 100.0) * (sorted.Count - 1)), 0, sorted.Count - 1);
        return sorted[idx];
    }
}
