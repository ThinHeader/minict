using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MinictAgent;

/// <summary>
/// 记住哪些键还按着，好在断线时一次性松开。
///
/// 为什么需要它：手机端在锁屏、切后台、Wi-Fi 瞬断、甚至只是被系统打断时，
/// 都可能来不及发 UP。电脑那头就成了「Ctrl 一直按着」或者「鼠标左键按着不放」，
/// 用户的所有操作都变得诡异，而且看起来像是被控端坏了。
///
/// 这类状态不能靠协议保证，只能在这一端兜底。
/// </summary>
internal static class InputState
{
    private static readonly object Lock = new();
    private static readonly HashSet<ushort> Keys = new();
    private static readonly HashSet<byte> Buttons = new();

    public static void SetKey(ushort vk, bool down)
    {
        lock (Lock)
        {
            if (down) Keys.Add(vk);
            else Keys.Remove(vk);
        }
    }

    public static void SetButton(byte button, bool down)
    {
        lock (Lock)
        {
            if (down) Buttons.Add(button);
            else Buttons.Remove(button);
        }
    }

    /// <summary>松开所有还按着的键和鼠标键。可重复调用。</summary>
    public static void ReleaseAll()
    {
        ushort[] keys;
        byte[] buttons;

        lock (Lock)
        {
            if (Keys.Count == 0 && Buttons.Count == 0) return;
            keys = Keys.ToArray();
            buttons = Buttons.ToArray();
            Keys.Clear();
            Buttons.Clear();
        }

        foreach (var vk in keys)
            InputInjector.Key(vk, false);

        foreach (var b in buttons)
        {
            // 坐标无所谓，UP 事件的位置不会造成新的点击
            InputInjector.MouseButton(0, 0, b, false);
        }

        Debug.WriteLine($"[input] 断线释放 {keys.Length} 个键 / {buttons.Length} 个鼠标键");
    }
}

/// <summary>
/// 把主控端的输入注入到本机。
/// 鼠标用 SendInput 绝对坐标，键盘用虚拟键码，文本一律走剪贴板粘贴。
/// </summary>
internal static class InputInjector
{
    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_TAB = 0x09;

    /// <summary>用于把剪贴板操作 marshal 回 STA 的 UI 线程。</summary>
    public static Control? UiMarshalTarget;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>前台窗口是不是被控端自己。是的话粘贴会粘到自己身上，必须先让开。</summary>
    private static bool IsOwnWindowForeground()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    private static void Send(INPUT input)
    {
        var arr = new[] { input };
        uint sent = SendInput(1, arr, Marshal.SizeOf<INPUT>());
        if (sent == 0)
            Debug.WriteLine("[input] SendInput failed: " + Marshal.GetLastWin32Error());
    }

    public static void MouseMove(ushort nx, ushort ny)
    {
        Send(new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE
                }
            }
        });
    }

    public static void MouseButton(ushort nx, ushort ny, byte button, bool down)
    {
        uint flag = button switch
        {
            1 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            2 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP
        };

        Send(new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | flag
                }
            }
        });
    }

    public static void Wheel(short delta)
    {
        Send(new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = MOUSEEVENTF_WHEEL,
                    mouseData = unchecked((uint)delta)
                }
            }
        });
    }

    public static bool Key(ushort vk, bool down)
    {
        var arr = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        dwFlags = down ? 0u : KEYEVENTF_KEYUP
                    }
                }
            }
        };

        return SendInput(1, arr, Marshal.SizeOf<INPUT>()) != 0;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder text, int max);

    /// <summary>前台窗口的描述，只用于日志——粘错了地方时得知道粘到哪儿去了。</summary>
    private static string ForegroundDescription()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "(无前台窗口)";

            GetWindowThreadProcessId(hwnd, out uint pid);
            string proc;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                proc = p.ProcessName + ".exe";
            }
            catch { proc = "pid " + pid; }

            var sb = new System.Text.StringBuilder(256);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (title.Length > 40) title = title[..40] + "…";

            return string.IsNullOrWhiteSpace(title) ? proc : $"{proc}「{title}」";
        }
        catch
        {
            return "(读取失败)";
        }
    }

    private static INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0u }
        }
    };

    private static INPUT UnicodeInput(char ch, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = 0,
                wScan = ch,
                dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0u)
            }
        }
    };

    /// <summary>
    /// 在这条线程上泵一会儿消息。
    ///
    /// 为什么非要有：剪贴板是**延迟渲染**的。我们 SetText 之后，数据并没有真的复制一份到系统里，
    /// 而是由"拥有者线程"在别人索取时才渲染出来（WM_RENDERFORMAT）。
    /// 粘贴时目标程序正是通过这个机制取数据——如果拥有者线程不泵消息，它就永远拿不到，
    /// 表现是 Ctrl+V 发出去了、目标窗口毫无反应，而且日志里一切正常。
    /// 这正是"剪贴板明明写成功了却没粘上"的那一部分。
    /// </summary>
    private static void PumpFor(int milliseconds)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// 写剪贴板，失败时立刻放弃（不硬等）。
    /// 返回 false 时 error 里是最后一次的失败原因和单次耗时。
    ///
    /// 为什么不重试：实测这台机器上，OpenClipboard 被别人持有时
    /// 单次 Clipboard.SetText 会**自己卡满 1 秒**才抛异常（成功时只要 4ms）。
    /// 连续 6 次测量里 5 次失败、每次都耗时 1.0s 上下。也就是说重试一次
    /// 就是白等一秒，而结果几乎注定还是失败。
    ///
    /// 只有"几毫秒就失败"的情况才值得立刻重试——那通常是瞬时的 OLE 争用
    /// （右键菜单、拖放），不是别人长期持有。
    /// </summary>
    private static bool TrySetClipboard(string text, out string error)
    {
        error = "";
        long deadline = Environment.TickCount64 + 1200;
        int tries = 0;

        while (true)
        {
            tries++;
            var sw = Stopwatch.StartNew();

            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.Message}（第 {tries} 次，单次耗时 {sw.ElapsedMilliseconds}ms）";
            }

            // 单次就卡了几百毫秒 → 对方是长期持有，再试只是再卡一次
            if (sw.ElapsedMilliseconds > 250)
                return false;

            if (Environment.TickCount64 >= deadline)
                return false;

            Thread.Sleep(25);
        }
    }

    /// <summary>Ctrl+V。四个事件之间必须留间隔，见 PasteText 的说明。</summary>
    private static bool SendPasteChord()
    {
        bool ok = Key(VK_CONTROL, true);
        Thread.Sleep(12);
        ok &= Key(VK_V, true);
        Thread.Sleep(18);
        ok &= Key(VK_V, false);
        Thread.Sleep(8);
        ok &= Key(VK_CONTROL, false);
        return ok;
    }

    /// <summary>
    /// 绕开剪贴板，用 KEYEVENTF_UNICODE 把字符直接送进输入队列。
    ///
    /// 为什么这条兜底路可行：中文输入法只干预虚拟键码输入（它要组词、弹候选框），
    /// 而 Unicode 码元走的是另一条通路，直接落到焦点控件的 WM_CHAR 上，
    /// 输入法不会介入，所以不会出现"逐字符打字丢字、乱序"那个老问题
    /// —— 那是用 VK 码模拟打字的毛病，不是这条路线的毛病。
    ///
    /// 它只是兜底，不做主路径：粘贴是一个原子操作、一次 Ctrl+Z 就能整体撤销；
    /// 直送是几百个独立事件，慢、没法整体撤销、还可能被控件的输入长度限制截断。
    /// </summary>
    private static int TypeUnicode(string text, out bool denied)
    {
        // 局部变量中转：out 参数不能从本地函数里写，编译期直接 CS1628
        bool blocked = false;
        denied = false;
        int typed = 0;

        var batch = new List<INPUT>(64);

        void Flush()
        {
            if (batch.Count == 0) return;

            var arr = batch.ToArray();
            if (SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) == 0)
                blocked = true;

            batch.Clear();

            // 一次塞几千个事件会把部分程序的消息队列淹掉（Electron 系尤其明显），
            // 分小批送、每批之间让出几毫秒，代价是几十毫秒，换来的是不丢字。
            Thread.Sleep(4);
        }

        foreach (char ch in text)
        {
            switch (ch)
            {
                case '\r':
                    continue;
                case '\n':
                    batch.Add(KeyInput(VK_RETURN, false));
                    batch.Add(KeyInput(VK_RETURN, true));
                    break;
                case '\t':
                    batch.Add(KeyInput(VK_TAB, false));
                    batch.Add(KeyInput(VK_TAB, true));
                    break;
                default:
                    // 代理对（emoji 等）的两个 UTF-16 码元必须挨着送，系统才能拼回一个字符，
                    // 所以不按 char 单独 Flush。
                    batch.Add(UnicodeInput(ch, false));
                    batch.Add(UnicodeInput(ch, true));
                    break;
            }

            typed++;
            if (batch.Count >= 64) Flush();
        }

        Flush();
        denied = blocked;
        return typed;
    }

    /// <summary>
    /// 文本注入：写剪贴板 → Ctrl+V → 还原剪贴板；剪贴板拿不到时退回 Unicode 直送。
    ///
    /// 整段跑在一条独立的 STA 线程上，不占 UI 线程。原因很具体：剪贴板被占用时，
    /// 单次 Clipboard.SetText 会自己卡满 1 秒才抛异常（实测 1009–1019ms，成功时 4ms）。
    /// 放在 UI 线程上就是界面整整卡一秒——托盘不响应、状态行不刷新，
    /// 而这一秒里什么有用的事都没做。
    ///
    /// 可靠性靠四件事，缺一样就会变成"有时候粘不上"：
    /// 1. 剪贴板是全局单例，谁都能锁住它，写不进必须有第二条通路（Unicode 直送）；
    /// 2. Ctrl 和 V 之间要留间隔，零间隔连发会被部分程序当误触丢掉；
    /// 3. 目标窗口可能已经换了，必须记下到底粘到了哪儿；
    /// 4. 失败必须落盘，否则用户只能说"没反应"，没法查。
    /// </summary>
    public static void PasteText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var target = UiMarshalTarget;
        if (target is null || target.IsDisposed)
        {
            VoiceRecognizer.Log("[粘贴] 没有可用的 UI 线程，跳过");
            return;
        }

        var worker = new Thread(() => DoPaste(text, target))
        {
            IsBackground = true,
            Name = "minict-paste"
        };

        // Clipboard 只能在单线程单元里调用，工作线程必须显式声明 STA
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    private static void DoPaste(string text, Control target)
    {
        try
        {
            // 自己被选中时 Ctrl+V 会粘到自己的窗口里，先把窗口让出去。
            // Hide 只能在 UI 线程做，所以这里 BeginInvoke 过去，然后轮询等它生效。
            if (IsOwnWindowForeground())
            {
                try { target.BeginInvoke(new Action(() => target.Hide())); } catch { }
                for (int i = 0; i < 15 && IsOwnWindowForeground(); i++)
                    Thread.Sleep(8);
            }

            // 粘到哪儿去了必须记下来。语音是"松手之后 0.2–1 秒"才注入的，
            // 这期间用户可能已经点了别的窗口，文本就落到了新焦点上。
            // 光看"没粘上"是判断不出来的，得知道当时的前台是谁。
            string where = ForegroundDescription();

            string? backup = null;
            try
            {
                if (Clipboard.ContainsText())
                    backup = Clipboard.GetText();
            }
            catch { }

            // 剪贴板写入：写不进就换 Unicode 直送，不再"写不进就算了"。
            // OpenClipboard 是独占的，UU远程 / ToDesk 的剪贴板同步、Office、
            // 各类剪贴板历史工具都在盯它，撞上了就抛 ExternalException。
            bool copied = TrySetClipboard(text, out string clipError);

            if (!copied)
            {
                int typed = TypeUnicode(text, out bool denied);
                VoiceRecognizer.Log(
                    $"[粘贴] 剪贴板写不进（{clipError}），已改用 Unicode 直送 {typed} 字 → {where}" +
                    (denied
                        ? $"。SendInput 被拒绝（错误码 {Marshal.GetLastWin32Error()}），" +
                          "目标若是管理员权限程序则无解"
                        : ""));

                // 没写剪贴板，就没有要还原的内容
                return;
            }

            // 写进剪贴板只是"登记"，真正把数据交出去要等对方来要。
            // 先泵 120ms 让 OLE 把这次写入铺开，再按 Ctrl+V。
            PumpFor(120);

            bool ok = SendPasteChord();

            // Ctrl+V 之后还要再泵一会儿：目标程序解码粘贴、回头向我们要数据，
            // 全发生在这一两百毫秒里。不泵的话它就只能拿到空内容。
            PumpFor(250);

            if (!ok)
            {
                // 错误码 5 = 拒绝访问，几乎总是因为前台程序以管理员身份运行：
                // Windows 的 UIPI 不允许低权限进程向高权限窗口注入输入，无解，只能告知。
                VoiceRecognizer.Log($"[粘贴] SendInput 被拒绝（错误码 {Marshal.GetLastWin32Error()}），" +
                                    $"目标 {where}。若目标是管理员权限程序，注入必然失败");
            }
            else
            {
                VoiceRecognizer.Log($"[粘贴] 粘到 {where}");
            }

            if (backup is null)
                return;

            // 等目标程序真正把剪贴板内容取走再还原。原来用 UI 线程的 WinForms Timer，
            // 现在在工作线程上，泵消息等待更合适：还原本身也要靠这条线程渲染数据。
            PumpFor(600);

            try
            {
                if (Clipboard.ContainsText())
                    Clipboard.SetText(backup);
            }
            catch { }
        }
        catch (Exception ex)
        {
            VoiceRecognizer.Log("[粘贴] 异常：" + ex.Message);
        }
    }
}
