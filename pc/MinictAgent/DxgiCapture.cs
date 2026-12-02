using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MinictAgent;

/// <summary>
/// DXGI Desktop Duplication 抓屏：显卡直接把当前桌面帧交给一个 staging 纹理，
/// CPU 只做一次内存拷贝。
///
/// 为什么非要有这条路：GDI 的 BitBlt 读一次 1920×1080，在没独显的轻薄本
/// （四核 + Intel HD 520）实测 <b>58ms</b>，纯 CPU 逐行拷，帧率天花板就是 13fps，
/// 再怎么调缩放和 JPEG 参数都没用。DXGI 的读回是 DMA 拷贝，同一台机器 10ms 级别。
///
/// 拿不到就返回 false，上层退回 <see cref="DesktopCapture"/>：
/// 远程桌面会话、驱动太老、被别的录屏/投屏软件占满（一个输出最多 4 路）、
/// 混合显卡上设备建不起来，都会走到这条兜底路。
/// </summary>
internal sealed class DxgiCapture : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private int _texW;
    private int _texH;

    private byte[]? _buffer;
    private GCHandle _pin;
    private Bitmap? _wrap;
    private int _bufW;
    private int _bufH;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public long LastGrabMs { get; private set; }
    public string? FailReason { get; private set; }
    public bool IsReady => _duplication is not null;

    public bool TryInitialize()
    {
        Dispose();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

            for (uint ai = 0; ai < 8; ai++)
            {
                if (factory.EnumAdapters1(ai, out var adapter).Failure) break;

                using (adapter)
                {
                    for (uint oi = 0; oi < 8; oi++)
                    {
                        if (adapter.EnumOutputs(oi, out var output).Failure) break;

                        using (output)
                        {
                            var coords = output.Description.DesktopCoordinates;
                            // 只接管主屏（左上角在原点的那块）
                            if (coords.Left != 0 || coords.Top != 0) continue;

                            if (TryBind(adapter, output, coords.Right - coords.Left, coords.Bottom - coords.Top))
                                return true;
                        }
                    }
                }
            }

            FailReason ??= "没有可用的 DXGI 输出";
            return false;
        }
        catch (Exception ex)
        {
            FailReason = ex.Message;
            return false;
        }
    }

    private bool TryBind(IDXGIAdapter1 adapter, IDXGIOutput output, int w, int h)
    {
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        try
        {
            using var output1 = output.QueryInterface<IDXGIOutput1>();

            var levels = new[]
            {
                FeatureLevel.Level_11_1, FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1, FeatureLevel.Level_10_0
            };
            var res = D3D11.D3D11CreateDevice(
                adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels,
                out device, out context);
            if (res.Failure || device is null || context is null)
            {
                FailReason = "D3D11 设备创建失败 " + res.Description;
                return false;
            }

            var dup = output1.DuplicateOutput(device);
            if (dup is null)
            {
                FailReason = "DuplicateOutput 返回空";
                return false;
            }

            _device = device;
            _context = context;
            _duplication = dup;
            Width = w;
            Height = h;
            return true;
        }
        catch (Exception ex)
        {
            context?.Dispose();
            device?.Dispose();
            FailReason = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 取一帧。timeoutMs 内桌面没变化就返回 false —— 这是正常的，不是错误：
    /// 画面静止时本来就该一帧都不发。
    /// </summary>
    /// <param name="half">
    /// 出半尺寸（宽高各 ÷2）。不是缩略图，是给弱网准备的省流量档：
    /// 读回时顺手做 2×2 平均，几乎不额外花钱，帧体积降到四分之一。
    /// </param>
    public bool TryGrab(int timeoutMs, bool half, out Bitmap bitmap)
    {
        bitmap = null!;
        if (_duplication is null || _context is null) return false;

        uint timeout = (uint)Math.Max(0, timeoutMs);
        var res = _duplication.AcquireNextFrame(timeout, out _, out var resource);

        if (res == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            LastGrabMs = 0;
            return false;
        }

        if (res.Failure)
        {
            FailReason = res.Description;
            if (res == Vortice.DXGI.ResultCode.AccessLost || res.Code == unchecked((int)0x887A0027))
                Dispose(); // 分辨率/会话变了，下一次调用会重新初始化
            return false;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var tex = resource.QueryInterface<ID3D11Texture2D>();
            var desc = tex.Description;

            if (_staging is null || _texW != (int)desc.Width || _texH != desc.Height)
                CreateStaging(desc);

            _context.CopyResource(_staging!, tex);

            var box = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                ReadRows(box.DataPointer, (int)box.RowPitch, (int)desc.Width, (int)desc.Height, half);
            }
            finally
            {
                _context.Unmap(_staging!, 0);
            }

            LastGrabMs = sw.ElapsedMilliseconds;
            bitmap = _wrap!;
            return true;
        }
        catch (Exception ex)
        {
            FailReason = ex.Message;
            return false;
        }
        finally
        {
            try { _duplication.ReleaseFrame(); } catch { }
        }
    }

    // 注意：指针必须用 IntPtr 传。中途转 int 会把 64 位地址截断，
    // 在 4GB 以上分配的显存映射上直接踩坏托管堆（CLR 0x80131506）。
    private void ReadRows(IntPtr srcPtr, int rowPitch, int w, int h, bool half)
    {
        int w2 = half ? w / 2 : w;
        int h2 = half ? h / 2 : h;
        int rowBytes = w2 * 4;

        if (_buffer is null || _bufW != w2 || _bufH != h2)
        {
            _wrap?.Dispose();
            if (_pin.IsAllocated) _pin.Free();

            _buffer = new byte[rowBytes * h2];
            _pin = GCHandle.Alloc(_buffer, GCHandleType.Pinned);
            // 正 stride + 自上而下：和 DXGI 的 B8G8R8A8 内存布局一致，编码器直接读
            _wrap = new Bitmap(w2, h2, rowBytes, PixelFormat.Format32bppRgb, _pin.AddrOfPinnedObject());
            _bufW = w2;
            _bufH = h2;
        }

        unsafe
        {
            byte* dst = (byte*)_pin.AddrOfPinnedObject();
            byte* src = (byte*)srcPtr;

            if (!half)
            {
                if (rowPitch == rowBytes)
                {
                    Buffer.MemoryCopy(src, dst, (long)rowBytes * h, (long)rowBytes * h);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        Buffer.MemoryCopy(src + (long)y * rowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
                }
                return;
            }

            // 2×2 平均。掩码法做通道平均：每个通道先清掉最低位再右移，
            // 避免逐通道拆包，整个 1080p→540p 只要几毫秒。
            for (int y = 0; y < h2; y++)
            {
                uint* s0 = (uint*)(src + (long)(y * 2) * rowPitch);
                uint* s1 = (uint*)(src + (long)(y * 2 + 1) * rowPitch);
                uint* d = (uint*)(dst + (long)y * rowBytes);

                for (int x = 0; x < w2; x++)
                {
                    int i = x * 2;
                    uint a = s0[i], b = s0[i + 1], c = s1[i], e = s1[i + 1];
                    d[x] = ((a & 0xFCFCFCFC) >> 2) + ((b & 0xFCFCFCFC) >> 2)
                         + ((c & 0xFCFCFCFC) >> 2) + ((e & 0xFCFCFCFC) >> 2);
                }
            }
        }
    }

    private void CreateStaging(Texture2DDescription src)
    {
        _staging?.Dispose();
        var desc = src;
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.BindFlags = BindFlags.None;
        desc.MiscFlags = ResourceOptionFlags.None;
        desc.MipLevels = 1;
        desc.ArraySize = 1;
        _staging = _device!.CreateTexture2D(desc);
        _texW = (int)desc.Width;
        _texH = (int)desc.Height;
    }

    public void Dispose()
    {
        _wrap?.Dispose();
        _wrap = null;
        if (_pin.IsAllocated) _pin.Free();
        _buffer = null;

        _staging?.Dispose();
        _staging = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _texW = 0;
        _texH = 0;
    }
}
