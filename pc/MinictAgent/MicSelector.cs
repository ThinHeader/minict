using NAudio.Wave;

namespace MinictAgent;

internal sealed record MicDevice(int Index, string Name, bool Virtual);

/// <summary>
/// 录音设备选择。
///
/// 为什么需要这个：Windows 的默认录音设备经常不是真的麦克风。
/// 装了 ToDesk、UU远程、VoiceMeeter、OBS 这类软件后，它们的虚拟声卡会插到设备列表里，
/// 有时还会顶掉默认设备。虚拟设备打开是完全成功的——回调照常来、字节照常有，
/// 但内容是纯静音。表现出来就是"按住说话、松手永远说没听清"，
/// 而且从代码上完全看不出问题，因为录音、解码、注入每一步都没报错。
///
/// 实测这台机器：默认设备峰值 2（ToDesk 虚拟声卡），Realtek 麦克风阵列峰值 520。
///
/// 注意这只管"没指定设备时挑哪个默认值"。用户主动选虚拟设备是另一回事——
/// 他可能正走远程软件送进来的声音，那种情况下虚拟声卡就是唯一正确的选择，不能拦。
/// </summary>
internal static class MicSelector
{
    /// <summary>
    /// 名字像虚拟声卡或回环设备的。只用于两件事：给默认选择降权、在菜单里标个「虚拟」。
    /// 不再据此判它"不可用"——判断设备有没有声音只能看峰值，不能看名字。
    /// </summary>
    private static readonly string[] VirtualHints =
    {
        "virtual", "虚拟", "todesk", "uu远程", "vb-audio", "voicemeeter", "cable",
        "steam streaming", "nvidia broadcast", "loopback", "立体声混音", "stereo mix",
        "what u hear", "obs virtual", "screen capture", "dante", "asio"
    };

    /// <summary>出现这些词的更像真实麦克风。</summary>
    private static readonly string[] PhysicalHints =
    {
        "realtek", "high definition audio", "microphone", "麦克风", "array", "阵列",
        "headset", "耳机", "usb audio", "webcam", "麦克风阵列"
    };

    public static List<MicDevice> All()
    {
        var list = new List<MicDevice>();

        try
        {
            int count = WaveInEvent.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                string name;
                try
                {
                    name = (WaveInEvent.GetCapabilities(i).ProductName ?? "").Trim();
                    if (name.Length == 0) name = $"录音设备 {i}";
                }
                catch
                {
                    name = $"录音设备 {i}";
                }

                list.Add(new MicDevice(i, name, IsVirtual(name)));
            }
        }
        catch
        {
            // 没有音频子系统时返回空列表，调用方退回默认设备
        }

        return list;
    }

    public static bool IsVirtual(string name)
    {
        var lower = name.ToLowerInvariant();
        return VirtualHints.Any(h => lower.Contains(h));
    }

    private static int Score(MicDevice device)
    {
        int score = 0;

        if (device.Virtual) score -= 1000;

        var lower = device.Name.ToLowerInvariant();
        foreach (var hint in PhysicalHints)
        {
            if (lower.Contains(hint)) score += 40;
        }

        // Realtek 板载声卡是最常见的真实输入，优先
        if (lower.Contains("realtek")) score += 80;

        return score;
    }

    /// <summary>
    /// 挑一个最可能是真实麦克风的设备。返回 WAVE_MAPPER(-1) 表示只能用系统默认。
    /// </summary>
    public static int PickBest(out string name)
    {
        var all = All();

        if (all.Count == 0)
        {
            name = "系统默认输入设备";
            return -1;
        }

        var best = all.OrderByDescending(Score).ThenBy(d => d.Index).First();

        // 全是虚拟设备时不硬选，退回系统默认并把名字报出去，让用户自己决定
        if (best.Virtual)
        {
            name = best.Name + "（疑似虚拟设备）";
            return best.Index;
        }

        name = best.Name;
        return best.Index;
    }

    /// <summary>按名字找设备。设备插拔后索引会变，所以持久化的是名字。</summary>
    public static int ResolveByName(string? name, out string resolved)
    {
        var all = All();

        if (!string.IsNullOrWhiteSpace(name))
        {
            var hit = all.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                resolved = hit.Name;
                return hit.Index;
            }
        }

        return PickBest(out resolved);
    }
}
