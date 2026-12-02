using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MinictAgent;

/// <summary>
/// 桌面窗口枚举与直接激活。
///
/// 为什么需要它：手机上的「切窗」只能盲发 Alt+Tab，切换器在远端屏幕上一闪而过，
/// 手指这边根本不知道自己切到了哪个窗口，要连点好几次才碰上。把窗口列表拉到手机上，
/// 点哪个跳哪个，一次到位——这才是远控该有的切窗方式。
///
/// 难点不在枚举，在**抢前台**。Windows 只允许「当前持有前台焦点」或「刚收到过输入」
/// 的进程调用 SetForegroundWindow，否则静默失败（返回 true 但窗口不上来）。
/// 这里按三级降级处理：直接调用 → 挂靠前台线程 → 模拟一次 Alt 解除前台锁。
/// </summary>
internal static class WindowList
{
    public readonly record struct Entry(
        uint Hwnd,
        string Title,
        string Process,
        bool Minimized,
        bool Foreground);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;
    private const int GW_OWNER = 4;
    private const int SW_RESTORE = 9;

    /// <summary>标题长度上限。有些程序（浏览器）标题长到没边，截断省流量。</summary>
    private const int MaxTitle = 120;

    /// <summary>一次最多报这么多。超过的话手机列表也翻不完，没意义。</summary>
    private const int MaxEntries = 40;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder buf, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder buf, int max);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool doAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);

    private static IntPtr GetExStyle(IntPtr hWnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE)
                         : (IntPtr)GetWindowLong32(hWnd, GWL_EXSTYLE);

    /// <summary>
    /// UWP 应用在 Win10/11 上会留一堆「隐身」窗口：可见、有标题，但被 DWM 遮盖，
    /// 用户在 Alt+Tab 里根本看不到。不过滤的话列表里会冒出十几条「设置」「计算器」。
    /// </summary>
    private static bool IsCloaked(IntPtr hWnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0)
                return cloaked != 0;
        }
        catch
        {
            // dwmapi 在极简系统上可能缺失，拿不到就当没遮盖
        }
        return false;
    }

    /// <summary>枚举当前桌面上的可见主窗口，前台窗口排最前。</summary>
    public static List<Entry> Enumerate()
    {
        var list = new List<Entry>();
        IntPtr fg = GetForegroundWindow();
        uint selfPid = (uint)Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == selfPid) return true;

            // 工具窗口（浮动面板、托盘小窗）和子弹出窗不属于 Alt+Tab 语义
            if ((GetExStyle(hwnd).ToInt64() & WS_EX_TOOLWINDOW) != 0) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            if (IsCloaked(hwnd)) return true;

            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 2);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (title.Length == 0) return true;
            if (title.Length > MaxTitle) title = title[..MaxTitle] + "…";

            string proc = ProcessNameOf(pid);

            list.Add(new Entry(
                (uint)hwnd.ToInt64(),
                title,
                proc,
                IsIconic(hwnd),
                hwnd == fg));

            return list.Count < MaxEntries;
        }, IntPtr.Zero);

        // 前台窗口提到最前，其余保持 EnumWindows 给出的 Z 序。
        // 这里不能用 List.Sort——它是不稳定排序，会把 Z 序打乱，
        // 结果就是每打开一次列表，窗口顺序都不一样，反而更难找。
        int fgIndex = list.FindIndex(e => e.Foreground);
        if (fgIndex > 0)
        {
            var first = list[fgIndex];
            list.RemoveAt(fgIndex);
            list.Insert(0, first);
        }
        return list;
    }

    private static string ProcessNameOf(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            // 提权进程拿不到名字，这不是错误，正常现象
            return "";
        }
    }

    /// <summary>
    /// 把窗口切到前台。
    ///
    /// 前台锁是这里唯一的真问题：Windows 会静默拒绝非前台进程的 SetForegroundWindow。
    /// 三级降级，哪级成功就停。
    /// </summary>
    public static bool Activate(uint hwndValue)
    {
        IntPtr hwnd = (IntPtr)hwndValue;
        if (hwnd == IntPtr.Zero) return false;

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);

        // 一级：直接来。被控端一直在注入输入，通常本身就满足前台条件。
        if (TryForeground(hwnd)) return true;

        // 二级：把自己挂到前台线程的输入队列上，共享输入状态后再设前台
        IntPtr fg = GetForegroundWindow();
        uint fgPid;
        uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out fgPid);
        uint myThread = GetCurrentThreadId();
        bool attached = false;

        if (fgThread != 0 && fgThread != myThread)
        {
            try
            {
                attached = AttachThreadInput(myThread, fgThread, true);
                if (TryForeground(hwnd)) return true;
            }
            finally
            {
                if (attached) AttachThreadInput(myThread, fgThread, false);
            }
        }

        // 三级：模拟一次 Alt 按下抬起。系统认定「用户刚操作过」，前台锁暂时解除。
        keybd_event(0x12, 0, 0, UIntPtr.Zero);
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        Thread.Sleep(20);

        return TryForeground(hwnd);
    }

    private static bool TryForeground(IntPtr hwnd)
    {
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        SetFocus(hwnd);
        Thread.Sleep(10);
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// 二进制编码，省掉 JSON 依赖、也省掉标题里引号转义的坑。
    /// <code>
    /// uint16 count
    /// repeat count: uint32 hwnd | uint8 flags | uint16 procLen | proc | uint16 titleLen | title
    /// </code>
    /// flags: bit0 最小化，bit1 当前前台。
    /// </summary>
    public static byte[] Encode(List<Entry> entries)
    {
        int size = 2;
        var procBytes = new byte[entries.Count][];
        var titleBytes = new byte[entries.Count][];

        for (int i = 0; i < entries.Count; i++)
        {
            procBytes[i] = Encoding.UTF8.GetBytes(entries[i].Process);
            titleBytes[i] = Encoding.UTF8.GetBytes(entries[i].Title);
            size += 4 + 1 + 2 + procBytes[i].Length + 2 + titleBytes[i].Length;
        }

        var buf = new byte[size];
        var span = buf.AsSpan();
        BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)entries.Count);

        int off = 2;
        for (int i = 0; i < entries.Count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span[off..], entries[i].Hwnd);
            off += 4;

            byte flags = 0;
            if (entries[i].Minimized) flags |= 0x01;
            if (entries[i].Foreground) flags |= 0x02;
            span[off++] = flags;

            BinaryPrimitives.WriteUInt16BigEndian(span[off..], (ushort)procBytes[i].Length);
            off += 2;
            procBytes[i].CopyTo(span[off..]);
            off += procBytes[i].Length;

            BinaryPrimitives.WriteUInt16BigEndian(span[off..], (ushort)titleBytes[i].Length);
            off += 2;
            titleBytes[i].CopyTo(span[off..]);
            off += titleBytes[i].Length;
        }

        return buf;
    }
}
