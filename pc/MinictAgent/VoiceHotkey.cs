using System.Runtime.InteropServices;

namespace MinictAgent;

/// <summary>
/// 一个全局热键的键位：修饰键 + 主键。
/// Text 存的是用户看得懂的写法，也直接写进 minict.cfg。
/// </summary>
internal sealed class HotkeyBinding
{
    public uint Modifiers { get; }
    public uint Vk { get; }
    public string Text { get; }

    public HotkeyBinding(uint modifiers, uint vk, string text)
    {
        Modifiers = modifiers;
        Vk = vk;
        Text = text;
    }
}

/// <summary>
/// 被控端本机语音输入的全局热键。
///
/// 为什么要有这条路：默认音源是手机麦克风——人就在电脑前、手机扔在桌上、
/// 或者根本没连手机，只是想在电脑上补一句话。这时最顺手的动作是手不离键盘，
/// 按住一个键说完松手，文字直接落到焦点窗口。
///
/// 为什么用 RegisterHotKey 而不是 WH_KEYBOARD_LL 钩子：钩子回调要求几十毫秒内返回，
/// 稍慢就被系统静默摘掉，而且能看到全系统的键（安全软件也会盯上）。
/// RegisterHotKey 只报我们注册的那一个组合，代价是组合键必须"独占"。
///
/// 为什么默认不用 Alt 组合：RegisterHotKey 挡住的是主键，Alt 的 keydown 照样
/// 送到前台窗口。按住说一两秒话，前台程序的菜单栏就被激活了——很脏。
/// 所以默认给 Ctrl+Shift+Space，Shift 和 Ctrl 单独按都没有副作用。
///
/// 为什么不用 Ctrl+Space：那是输入法切换，抢了它用户会疯。
/// </summary>
internal static class VoiceHotkeys
{
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;

    /// <summary>长按不重复触发。不加这个，按住 Space 会每隔几十毫秒收一次 WM_HOTKEY。</summary>
    public const uint MOD_NOREPEAT = 0x4000;

    private static readonly Dictionary<string, uint> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SPACE"] = 0x20,
        ["TAB"] = 0x09,
        ["ENTER"] = 0x0D,
        ["ESC"] = 0x1B,
        ["`"] = 0xC0,
        ["-"] = 0xBD,
        ["="] = 0xBB,
        ["["] = 0xDB,
        ["]"] = 0xDD,
        [";"] = 0xBA,
        ["'"] = 0xDE,
        [","] = 0xBC,
        ["."] = 0xBE,
        ["/"] = 0xBF,
        ["\\"] = 0xDC,
    };

    /// <summary>托盘菜单里给的几个选项。都是无副作用的键。</summary>
    public static readonly HotkeyBinding[] Presets =
    {
        new(MOD_CONTROL | MOD_SHIFT, 0x20, "Ctrl+Shift+Space"),
        new(0, 0x78, "F9"),
        new(MOD_CONTROL | MOD_SHIFT, 0x78, "Ctrl+Shift+F9"),
    };

    public static HotkeyBinding Default => Presets[0];

    /// <summary>
    /// 把配置里的字符串解析成键位。
    /// null / 空 → 默认值；"off" / "none" / "-" → 禁用（返回 null）；
    /// 认不出来 → 回落默认值，不让一个手改坏的值把功能关死。
    /// </summary>
    public static HotkeyBinding? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Default;

        var raw = text.Trim();

        if (raw.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            raw == "-")
            return null;

        foreach (var preset in Presets)
            if (preset.Text.Equals(raw, StringComparison.OrdinalIgnoreCase))
                return preset;

        // 手写配置也认：Ctrl+Alt+K 这种
        uint mods = 0;
        uint vk = 0;
        bool hasKey = false;

        foreach (var token in raw.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = token.Trim();
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL": mods |= MOD_CONTROL; continue;
                case "SHIFT": mods |= MOD_SHIFT; continue;
                case "ALT": mods |= MOD_ALT; continue;
                case "WIN": mods |= MOD_WIN; continue;
            }

            if (TryParseKey(part, out uint key))
            {
                vk = key;
                hasKey = true;
            }
        }

        return hasKey ? new HotkeyBinding(mods, vk, raw) : Default;
    }

    private static bool TryParseKey(string part, out uint vk)
    {
        vk = 0;
        if (part.Length == 1)
        {
            char c = char.ToUpperInvariant(part[0]);
            if (c >= 'A' && c <= 'Z') { vk = c; return true; }
            if (c >= '0' && c <= '9') { vk = c; return true; }
        }

        if (part.Length >= 2 &&
            (part[0] == 'F' || part[0] == 'f') &&
            int.TryParse(part[1..], out int n) && n >= 1 && n <= 24)
        {
            vk = (uint)(0x70 + n - 1);
            return true;
        }

        return NamedKeys.TryGetValue(part, out vk);
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// 主键此刻按没按着。
    ///
    /// WM_HOTKEY 只有"按下"没有"松开"，而"按住说话"必须知道什么时候松手。
    /// RegisterHotKey 挡住的是消息投递，不是键盘状态本身，所以这里读得到真实按键。
    /// </summary>
    public static bool IsDown(uint vk) => (GetAsyncKeyState((int)vk) & 0x8000) != 0;
}
