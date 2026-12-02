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

    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;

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

    public static void Key(ushort vk, bool down)
    {
        Send(new INPUT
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
        });
    }

    /// <summary>
    /// 文本注入：写剪贴板 → Ctrl+V → 还原剪贴板。
    /// 不要改成逐字符 SendInput，中文输入法开着的时候会丢字、乱序、弹候选框。
    /// </summary>
    public static void PasteText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var target = UiMarshalTarget;
        if (target is null || target.IsDisposed)
            return;

        try
        {
            target.BeginInvoke(new Action(() =>
            {
                // 自己被选中时 Ctrl+V 会粘到自己的窗口里，先把窗口让出去。
                // 原来固定 Sleep(80)，等于每句话白等 80ms —— 而实际上窗口让出
                // 前台通常只要几毫秒。改成轮询，正常情况立刻返回，最多等 120ms。
                if (IsOwnWindowForeground())
                {
                    target.Hide();
                    for (int i = 0; i < 15 && IsOwnWindowForeground(); i++)
                        Thread.Sleep(8);
                }

                string? backup = null;
                try
                {
                    if (Clipboard.ContainsText())
                        backup = Clipboard.GetText();
                }
                catch { }

                try
                {
                    Clipboard.SetText(text);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("[paste] clipboard set failed: " + ex.Message);
                    return;
                }

                Key(VK_CONTROL, true);
                Key(VK_V, true);
                Key(VK_V, false);
                Key(VK_CONTROL, false);

                if (backup is null)
                    return;

                var restore = new System.Windows.Forms.Timer { Interval = 600 };
                restore.Tick += (_, _) =>
                {
                    restore.Stop();
                    restore.Dispose();
                    try
                    {
                        if (Clipboard.ContainsText())
                            Clipboard.SetText(backup);
                    }
                    catch { }
                };
                restore.Start();
            }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[paste] marshal failed: " + ex.Message);
        }
    }
}
