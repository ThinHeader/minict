using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MinictAgent;

internal sealed record MicDevice(int Index, string Name, bool Virtual);

/// <summary>
/// 录音设备枚举与选择。
///
/// 背景：装了 ToDesk、UU远程、VoiceMeeter、OBS 这类软件后，它们的虚拟声卡会插进录音设备列表，
/// 有时还会顶掉系统默认设备。虚拟设备打开是完全成功的——回调照常来、字节照常有，
/// 但可能整段都是静音。表现出来就是"按住说话、松手说没听清"，
/// 从代码上完全看不出问题，因为录音、解码、注入每一步都没报错。
///
/// 但"虚拟"不等于"不能用"：人不在电脑前、靠远程软件说话时，
/// 虚拟麦克风是唯一能收到人声的设备。所以这里只负责枚举和标记，不替用户判断取舍。
/// </summary>
internal static class MicSelector
{
    /// <summary>
    /// 名字像虚拟声卡或回环设备的。只用于在菜单里标个「虚拟」，不影响挑选。
    /// 不再据此判它"不可用"——设备有没有声音只能看峰值，不能看名字。
    /// </summary>
    private static readonly string[] VirtualHints =
    {
        "virtual", "虚拟", "todesk", "uu远程", "vb-audio", "voicemeeter", "cable",
        "steam streaming", "nvidia broadcast", "loopback", "立体声混音", "stereo mix",
        "what u hear", "obs virtual", "screen capture", "dante", "asio"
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

    /// <summary>
    /// 远程软件（UU远程 / ToDesk / 向日葵）注册的虚拟麦克风，只用于菜单上标一句说明。
    ///
    /// 它和 VoiceMeeter、OBS 这类虚拟声卡在提示语里必须分开：后者的输入源要用户自己接线，
    /// 没接就是纯静音；前者的输入源是远端那个人的嘴。
    /// </summary>
    public static bool IsRemoteMic(string name)
    {
        var lower = name.ToLowerInvariant();
        return RemoteHints.Any(h => lower.Contains(h));
    }

    private static readonly string[] RemoteHints =
    {
        "uu远程", "gameviewer", "todesk", "sunlogin", "向日葵", "oray", "rustdesk", "anydesk", "parsec"
    };

    /// <summary>
    /// 挑一个设备。返回 WAVE_MAPPER(-1) 表示用系统默认。
    ///
    /// 不做任何权重判断——原来这里按名字打分（虚拟 -1000、Realtek +80、物理关键词 +40），
    /// 本意是躲开 ToDesk / UU远程 装上来的虚拟声卡，因为人坐在电脑前时那些设备确实常被顶上默认位、
    /// 打开后是纯静音。但这个规则在另一头是反的：人不在电脑前、靠远程软件说话时，
    /// 唯一能收到人声的恰恰就是那个虚拟麦克风，按名字扣分等于把正确选项排到最后。
    ///
    /// 两头都是猜。而 Windows 早就知道答案：默认录音设备是用户在声音设置里亲手选的那个，
    /// 远程软件装好也会自己设过去。照用即可，不必替用户判断。
    /// </summary>
    public static int PickBest(out string name)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var def = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            string friendly = def.FriendlyName;

            // WaveIn 的设备名被截到 31 个字符，MMDevice 给的是完整名，用前缀对回去
            var hit = All().FirstOrDefault(d =>
                friendly.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                name = hit.Name;
                return hit.Index;
            }

            name = friendly;
            return -1;
        }
        catch
        {
            // 取不到默认端点（无音频子系统）就交给 WAVE_MAPPER 兜底
            name = "系统默认输入设备";
            return -1;
        }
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
