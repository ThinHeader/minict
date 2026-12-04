using NAudio.CoreAudioApi;

namespace MinictAgent;

internal enum VoiceSourceKind
{
    /// <summary>录音设备（MME）。真实麦克风，或者远程软件注册的虚拟麦克风。</summary>
    Microphone,

    /// <summary>输出设备的回环（WASAPI loopback）。抓的是"这台电脑正在放什么"。</summary>
    OutputLoopback,
}

/// <summary>
/// 语音识别的一个音源。
///
/// 为什么要有两类：远程控制软件（UU远程、ToDesk、向日葵）把对端人声送进电脑有两条完全不同的路，
/// 走哪条取决于软件实现，用户在界面上看不出来，代码也无从判断：
///
/// 1. <b>虚拟麦克风</b>——软件注册一个录音设备（"CABLE Output"、"ToDesk Virtual Audio" 之类），
///    它出现在 WaveIn 的枚举里，选它就能录到对端说的话。
/// 2. <b>播放到某台输出设备</b>——软件把对端人声当普通音频播放出去，
///    这时 WaveIn 里根本没有它，只有 WASAPI loopback 能抓到。
///
/// 两条都开着，用户选哪个都行，换软件也不用改代码。
///
/// 早期版本把第 1 类直接判成"虚拟声卡，采不到人声"并把它排除在自动选择之外——
/// 这个判断在"默认设备被虚拟声卡顶掉"的场景下是对的，但对"我就是要走远程软件"的用户
/// 完全帮了倒忙：他选不了，也看不懂为什么。
/// </summary>
internal sealed record VoiceSource(VoiceSourceKind Kind, int Index, string Name, bool Virtual)
{
    public bool IsLoopback => Kind == VoiceSourceKind.OutputLoopback;

    /// <summary>界面显示用的完整称呼。</summary>
    public string Label => IsLoopback ? $"输出声卡回环 · {Name}" : Name;

    /// <summary>写进 minict.cfg 的值。带 out: 前缀的是回环，老配置里的裸设备名照旧当麦克风。</summary>
    public string Persist => IsLoopback ? "out:" + Name : Name;

    private const string LoopbackPrefix = "out:";

    /// <summary>所有可选的音源：先回环（远程应用的声音），后麦克风。</summary>
    public static List<VoiceSource> All()
    {
        var list = new List<VoiceSource>();

        foreach (var d in MicSelector.All())
            list.Add(new VoiceSource(VoiceSourceKind.Microphone, d.Index, d.Name, d.Virtual));

        var renders = RenderNames();
        for (int i = 0; i < renders.Count; i++)
            list.Add(new VoiceSource(VoiceSourceKind.OutputLoopback, i, renders[i], false));

        return list;
    }

    public static VoiceSource Resolve(string? saved)
    {
        if (!string.IsNullOrWhiteSpace(saved))
        {
            if (saved.StartsWith(LoopbackPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var wanted = saved[LoopbackPrefix.Length..];
                var renders = RenderNames();
                int hit = renders.FindIndex(n => string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase));
                // 设备被拔掉或改名时下标为 -1：退回默认麦克风，别把用户卡在一个不存在的设备上
                if (hit >= 0)
                    return new VoiceSource(VoiceSourceKind.OutputLoopback, hit, renders[hit], false);
            }
            else
            {
                int idx = MicSelector.ResolveByName(saved, out string resolved);
                return new VoiceSource(VoiceSourceKind.Microphone, idx, resolved, MicSelector.IsVirtual(resolved));
            }
        }

        return DefaultMicrophone();
    }

    internal static VoiceSource DefaultMicrophone()
    {
        int idx = MicSelector.PickBest(out string name);
        return new VoiceSource(VoiceSourceKind.Microphone, idx, name, MicSelector.IsVirtual(name));
    }

    /// <summary>
    /// 输出设备的显示名。同名设备（这台机器就有两个"扬声器"）在后面补 #2、#3，
    /// 否则用户选了也说不清是哪一台，回查时还会永远命中第一个。
    /// </summary>
    public static List<string> RenderNames()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();

        foreach (var raw in RawRenderNames())
        {
            int n = counts.TryGetValue(raw, out int c) ? c + 1 : 1;
            counts[raw] = n;
            list.Add(n == 1 ? raw : $"{raw} #{n}");
        }

        return list;
    }

    private static List<string> RawRenderNames()
    {
        var names = new List<string>();
        MMDeviceEnumerator? en = null;

        try
        {
            en = new MMDeviceEnumerator();
            var coll = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

            foreach (var d in coll)
            {
                try { names.Add(d.FriendlyName); }
                catch { names.Add("输出设备"); }
            }
        }
        catch
        {
            // 没有音频子系统（无头服务器/精简系统）时返回空表，只留麦克风
        }
        finally
        {
            // MMDeviceCollection 在 NAudio 2.2.1 里没有实现 IDisposable，
            // 里面的 MMDevice 由各自的终结器回收。
            try { en?.Dispose(); } catch { }
        }

        return names;
    }

    /// <summary>
    /// 打开一个回环音源。<paramref name="device"/> 和 <paramref name="owner"/> 由调用方在用完后释放，
    /// 枚举器必须在设备还活着的时候一直持有。
    /// </summary>
    public static (MMDevice device, MMDeviceEnumerator owner)? OpenRender(string displayName)
    {
        var names = RenderNames();
        int want = names.FindIndex(n => string.Equals(n, displayName, StringComparison.OrdinalIgnoreCase));
        if (want < 0) return null;

        MMDeviceEnumerator? en = null;

        try
        {
            en = new MMDeviceEnumerator();
            var coll = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

            MMDevice? picked = null;
            int i = 0;
            foreach (var d in coll)
            {
                if (i == want && picked is null) picked = d;
                else { try { d.Dispose(); } catch { } }
                i++;
            }

            if (picked is null)
            {
                en.Dispose();
                return null;
            }

            return (picked, en);
        }
        catch
        {
            try { en?.Dispose(); } catch { }
            return null;
        }
    }
}
