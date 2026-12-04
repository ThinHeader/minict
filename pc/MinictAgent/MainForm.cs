using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Windows.Forms;

namespace MinictAgent;

public sealed class MainForm : Form
{
    private const int TcpPort = 47821;

    private readonly ScreenSource _source;
    private readonly FramePump _pump;
    private readonly VoiceRecognizer _voice;
    private readonly SessionServer _server;
    private readonly DiscoveryBeacon _beacon;
    private readonly System.Windows.Forms.Timer _uiTimer;

    private readonly Label _lblDevice = new();
    private readonly Label _lblAddress = new();
    private readonly Label _lblStatus = new();
    private readonly Label _lblPerf = new();
    private readonly Label _lblVoice = new();
    private readonly Label _lblMic = new();
    private readonly Label _lblHint = new();
    private readonly CheckBox _chkAllow = new();
    private readonly Button _btnVoiceTest;
    private readonly ToolStripMenuItem _mnForceLocal = new("手机按住时用电脑这头的音源");
    private readonly ToolStripMenuItem _mnHotkey = new("语音快捷键");
    private readonly NotifyIcon _tray;
    private bool _realExit;

    // ---- 被控端本机语音热键 ----
    private const int HotkeyId = 0x4D01;   // WM_HOTKEY 的 id，随便取的固定值
    private const int WM_HOTKEY = 0x0312;

    /// <summary>当前生效的键位。null = 用户关掉了快捷键。</summary>
    private HotkeyBinding? _hotkey = VoiceHotkeys.Default;

    /// <summary>注册成功没有。"被别的程序占了"必须让用户看见，否则按了没反应只能猜。</summary>
    private bool _hotkeyRegistered;

    /// <summary>这一句是不是快捷键起的头。松手只收自己开的这一句，不误伤手机那路。</summary>
    private volatile bool _hotkeyRecording;

    /// <summary>松手监听线程的停止信号。</summary>
    private volatile bool _watchRelease;

    public MainForm()
    {
        _source = new ScreenSource(new ScreenSourceOptions());
        _pump = new FramePump(_source);

        _voice = new VoiceRecognizer(Path.Combine(AppContext.BaseDirectory, "models", "sense-voice"));
        _voice.ForceLocalMic = AgentConfig.Get("voice.local") == "1";
        _voice.WarmUp();

        _server = new SessionServer(new SessionOptions { Port = TcpPort }, _pump, _voice);
        _beacon = new DiscoveryBeacon(TcpPort);

        _btnVoiceTest = new Button();

        BuildUi();

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Minict 被控端",
            Visible = true
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示窗口", null, (_, _) => ShowFromTray());
        menu.Items.Add("允许控制", null, (_, _) => _chkAllow.Checked = !_chkAllow.Checked);

        var micMenu = new ToolStripMenuItem("语音输入设备");
        micMenu.DropDownOpening += (_, _) => FillMicMenu(micMenu);
        menu.Items.Add(micMenu);

        // 快捷键子菜单：勾选项实时反映"按住说话"用的是哪种键。
        // 注册失败也要在这里说明白——不然用户按了没反应，只会以为程序坏了。
        _mnHotkey.DropDownOpening += (_, _) => FillHotkeyMenu();
        menu.Items.Add(_mnHotkey);

        _mnForceLocal.CheckOnClick = true;
        _mnForceLocal.Checked = _voice.ForceLocalMic;
        _mnForceLocal.ToolTipText = "默认用手机麦克风（就在嘴边）。勾上则忽略手机送来的音频，" +
                                    "改用这台电脑选的音源——包括输出声卡回环。";
        _mnForceLocal.Click += (_, _) =>
        {
            _voice.ForceLocalMic = _mnForceLocal.Checked;
            AgentConfig.Set("voice.local", _mnForceLocal.Checked ? "1" : "0");
            RefreshStatus();
        };
        menu.Items.Add(_mnForceLocal);

        menu.Items.Add("以管理员身份重启", null, (_, _) => RestartElevated());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowFromTray();

        _pump.Start();
        _beacon.SetSourceSize(_source.SourceWidth, _source.SourceHeight);
        _beacon.AllowControlProvider = () => _chkAllow.Checked;
        _beacon.Start();
        _server.Start();

        InputInjector.UiMarshalTarget = this;

        _server.Changed += () => BeginInvokeSafe(RefreshStatus);

        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += (_, _) => RefreshStatus();
        _uiTimer.Start();

        RefreshStatus();
        LogStartup();
    }

    /// <summary>热键只在第一次显示时应用一次。Hide 之后再次 Show 也会走 OnShown，
    /// 每次都重新注册会在中间留一段空窗，注册失败还会重复弹提示。</summary>
    private bool _hotkeyApplied;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        if (_hotkeyApplied) return;
        _hotkeyApplied = true;

        // 热键必须等窗口句柄存在才能注册。窗口 Hide 到托盘后句柄仍然在，热键一直有效。
        ApplyHotkey(AgentConfig.Get("voice.hotkey"), persist: false);
    }

    private void BuildUi()
    {
        Text = "Minict · 被控端";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(446, 412);
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9f);

        var title = new Label
        {
            Text = "Minict 被控端",
            Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold),
            ForeColor = Color.FromArgb(24, 24, 27),
            Location = new Point(28, 22),
            AutoSize = true
        };
        Controls.Add(title);

        var subtitle = new Label
        {
            Text = "同一局域网内，手机端会自动发现这台电脑",
            ForeColor = Color.FromArgb(113, 113, 122),
            Location = new Point(30, 56),
            AutoSize = true
        };
        Controls.Add(subtitle);

        ConfigureRow(_lblDevice, 94, Color.FromArgb(24, 24, 27), 10.5f, FontStyle.Bold);
        ConfigureRow(_lblAddress, 122, Color.FromArgb(37, 99, 235), 9f, FontStyle.Regular);
        ConfigureRow(_lblStatus, 150, Color.FromArgb(24, 24, 27), 9f, FontStyle.Regular);
        ConfigureRow(_lblPerf, 176, Color.FromArgb(113, 113, 122), 9f, FontStyle.Regular);
        ConfigureRow(_lblVoice, 202, Color.FromArgb(113, 113, 122), 9f, FontStyle.Regular);

        // 录音设备必须显式显示。默认设备常常是 ToDesk / UU远程 之类的虚拟声卡，
        // 录出来永远是静音，而界面上一切正常——这是最坑的一种失败。
        ConfigureRow(_lblMic, 226, Color.FromArgb(113, 113, 122), 9f, FontStyle.Regular);
        _lblMic.Text = $"音源：{_voice.SourceLabel}";
        _lblMic.Cursor = Cursors.Hand;
        _lblMic.Click += (_, _) => ShowMicMenu();

        var micTip = new ToolTip();
        micTip.SetToolTip(_lblMic, "点击切换语音音源：本机麦克风，或输出声卡回环（抓远程应用的声音）");

        _chkAllow.Text = "允许手机控制本机（关闭后只能观看）";
        _chkAllow.Checked = true;
        _chkAllow.Location = new Point(30, 256);
        _chkAllow.AutoSize = true;
        _chkAllow.ForeColor = Color.FromArgb(63, 63, 70);
        // 这里必须真的把开关写进服务端：之前只改了勾选框、没同步 AllowControl，
        // 取消勾选也照样能控制。
        _chkAllow.CheckedChanged += (_, _) =>
        {
            _server.AllowControl = _chkAllow.Checked;
            RefreshStatus();
        };
        Controls.Add(_chkAllow);

        var btnCopy = new Button
        {
            Text = "复制连接信息",
            Location = new Point(30, 292),
            Size = new Size(120, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(37, 99, 235),
            ForeColor = Color.White
        };
        btnCopy.FlatAppearance.BorderSize = 0;
        btnCopy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText($"{Environment.MachineName}  {_beacon.LocalAddress}:{TcpPort}");
                _lblHint.Text = "已复制到剪贴板";
            }
            catch { }
        };
        Controls.Add(btnCopy);

        _btnVoiceTest.Text = "试一下语音";
        _btnVoiceTest.Location = new Point(160, 292);
        _btnVoiceTest.Size = new Size(104, 34);
        _btnVoiceTest.FlatStyle = FlatStyle.Flat;
        _btnVoiceTest.ForeColor = Color.FromArgb(63, 63, 70);
        _btnVoiceTest.FlatAppearance.BorderColor = Color.FromArgb(212, 212, 216);
        _btnVoiceTest.Click += (_, _) => ToggleVoiceTest();
        Controls.Add(_btnVoiceTest);

        var btnExit = new Button
        {
            Text = "退出",
            Location = new Point(274, 292),
            Size = new Size(80, 34),
            FlatStyle = FlatStyle.Flat,
            ForeColor = Color.FromArgb(63, 63, 70)
        };
        btnExit.FlatAppearance.BorderColor = Color.FromArgb(212, 212, 216);
        btnExit.Click += (_, _) => ExitApp();
        Controls.Add(btnExit);

        _lblHint.Text = "关闭窗口会最小化到托盘，服务继续运行";
        _lblHint.ForeColor = Color.FromArgb(161, 161, 170);
        _lblHint.Location = new Point(30, 344);
        _lblHint.AutoSize = true;
        Controls.Add(_lblHint);

        FormClosing += (_, e) =>
        {
            if (_realExit) return;
            e.Cancel = true;
            Hide();
            _tray?.ShowBalloonTip(1200, "Minict 仍在运行", "被控端已最小化到托盘", ToolTipIcon.Info);
        };
    }

    /// <summary>不接手机也能验证语音链路：点一下开始，再点一下结束并上屏。</summary>
    private void ToggleVoiceTest()
    {
        if (_voice.IsActive)
        {
            _voice.Stop();
            _hotkeyRecording = false;
            _btnVoiceTest.Text = "试一下语音";
        }
        else
        {
            // 和快捷键一样，先踢掉手机那一路：否则手机松手发的 VOICE_STOP
            // 会把本机这句从中间截断（StopVoice 只认 _voiceOwner）。
            _server.ClaimLocalVoice();
            _voice.Start();
            _btnVoiceTest.Text = _voice.IsActive ? "结束（说话）" : "试一下语音";
        }
    }

    // ================= 被控端本机语音热键 =================

    /// <summary>
    /// 装上/换掉快捷键。saved 是配置里的原值（null 表示没配过）。
    /// persist=false 用于启动时读取，避免把默认值又写回配置文件。
    /// </summary>
    private void ApplyHotkey(string? saved, bool persist)
    {
        var binding = VoiceHotkeys.Parse(saved);

        // 正在录音时换键：先收尾这一句（会正常解码上屏），否则松手监听盯着旧键，
        // 新键又立刻生效，会出现"说一半被打断"的错觉。
        if (_hotkeyRecording) EndHotkeyVoice("切换快捷键");

        UnregisterVoiceHotkey();
        _hotkey = binding;

        if (binding is not null && IsHandleCreated)
        {
            // MOD_NOREPEAT：长按只报一次，否则按住 Space 会不停收到 WM_HOTKEY，
            // 每次都被当成"再按一下"把录音提前结束。
            _hotkeyRegistered = VoiceHotkeys.RegisterHotKey(
                Handle, HotkeyId, binding.Modifiers | VoiceHotkeys.MOD_NOREPEAT, binding.Vk);

            if (_hotkeyRegistered)
            {
                LogHotkey($"注册成功 {binding.Text}");
            }
            else
            {
                // 最常见的失败就是被输入法/录屏/远程工具占了。
                // 这里必须说清楚，否则用户按一下没反应，只会以为语音功能坏了。
                int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                LogHotkey($"注册失败 {binding.Text} err={err}");
                _tray?.ShowBalloonTip(3000,
                    "语音快捷键不可用",
                    $"{binding.Text} 已被其他程序占用。右键托盘图标 → 语音快捷键，换一个组合。",
                    ToolTipIcon.Warning);
            }
        }
        else
        {
            _hotkeyRegistered = false;
        }

        if (persist)
            AgentConfig.Set("voice.hotkey", binding?.Text ?? "off");

        UpdateHotkeyHint();
    }

    private void UnregisterVoiceHotkey()
    {
        if (!_hotkeyRegistered) return;
        try { VoiceHotkeys.UnregisterHotKey(Handle, HotkeyId); } catch { }
        _hotkeyRegistered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
        {
            OnVoiceHotkeyPressed();
            return;
        }

        base.WndProc(ref m);
    }

    /// <summary>按下快捷键：开始录本机麦克风，然后盯住松手。</summary>
    private void OnVoiceHotkeyPressed()
    {
        // 松手没被检测到（键盘被别的钩子吃掉、系统卡顿）时，再按一次当作结束。
        // 这条兜底不能少：没有它，一次误判就要等到 30 秒超时才恢复。
        if (_hotkeyRecording)
        {
            EndHotkeyVoice("再按一次");
            return;
        }

        // 抢麦：手机可能正按着说话。后按的赢，和手机端之间的策略保持一致。
        _server.ClaimLocalVoice();

        _voice.Start();

        // 模型还在加载、或者麦克风打不开时 VoiceRecognizer 已经弹窗报过原因了，
        // 这里只看状态，不重复报错。
        if (!_voice.IsActive) return;

        _hotkeyRecording = true;
        StartReleaseWatch();
        RefreshStatus();
    }

    /// <summary>
    /// WM_HOTKEY 只有按下没有抬起，所以自己盯着主键状态。
    ///
    /// 用一个常驻短线程而不是 Timer：Timer 挂在 UI 线程上，而这期间 UI 线程
    /// 可能正在忙（列表窗口、剪贴板粘贴），松手就会漏检。
    /// </summary>
    private void StartReleaseWatch()
    {
        var binding = _hotkey;
        if (binding is null) return;

        _watchRelease = true;

        var thread = new Thread(() =>
        {
            // 按下瞬间主键必然在按下状态。给 150ms 容错，避免键盘抖动一下就被判成松手。
            Thread.Sleep(150);

            long started = Environment.TickCount64;

            while (_watchRelease && _hotkeyRecording)
            {
                // 用户中途按了界面按钮结束，或者麦克风自己断了，线程就该退场
                if (!_voice.IsActive)
                {
                    _hotkeyRecording = false;
                    return;
                }

                if (!VoiceHotkeys.IsDown(binding.Vk))
                {
                    EndHotkeyVoice("松手");
                    return;
                }

                // 和 VoiceRecognizer 的 30 秒上限对齐：攒更长的音频，解码要等好几秒，
                // 而且 SenseVoice 对超长音频的准确率会掉。
                if (Environment.TickCount64 - started > 30_000)
                {
                    EndHotkeyVoice("超时 30 秒");
                    return;
                }

                Thread.Sleep(15);
            }
        })
        {
            IsBackground = true,
            Name = "minict-hotkey-watch"
        };

        thread.Start();
    }

    private void EndHotkeyVoice(string reason)
    {
        if (!_hotkeyRecording) return;

        _hotkeyRecording = false;
        _watchRelease = false;

        LogHotkey($"结束录音（{reason}）");
        _voice.Stop();

        BeginInvokeSafe(RefreshStatus);
    }

    private void FillHotkeyMenu()
    {
        _mnHotkey.DropDownItems.Clear();

        foreach (var preset in VoiceHotkeys.Presets)
        {
            var captured = preset;
            var item = new ToolStripMenuItem(preset.Text)
            {
                Checked = _hotkey?.Text == preset.Text,
                CheckOnClick = false
            };
            item.Click += (_, _) => ApplyHotkey(captured.Text, persist: true);
            _mnHotkey.DropDownItems.Add(item);
        }

        _mnHotkey.DropDownItems.Add(new ToolStripSeparator());

        var off = new ToolStripMenuItem("不使用快捷键")
        {
            Checked = _hotkey is null
        };
        off.Click += (_, _) => ApplyHotkey("off", persist: true);
        _mnHotkey.DropDownItems.Add(off);

        if (_hotkey is not null && !_hotkeyRegistered)
        {
            var warn = new ToolStripMenuItem("（注册失败：已被其他程序占用）")
            {
                Enabled = false
            };
            _mnHotkey.DropDownItems.Add(warn);
        }
    }

    private void UpdateHotkeyHint()
    {
        if (_hotkey is null)
        {
            _mnHotkey.Text = "语音快捷键（关）";
            _lblHint.Text = "关闭窗口会最小化到托盘，服务继续运行";
            return;
        }

        _mnHotkey.Text = $"语音快捷键（{_hotkey.Text}）";

        string prefix = _hotkeyRegistered
            ? $"按住 {_hotkey.Text} 用「{_voice.SourceLabel}」说话，松手自动上屏"
            : $"{_hotkey.Text} 被占用，语音快捷键不可用";

        _lblHint.Text = prefix + "\n关闭窗口会最小化到托盘，服务继续运行";
    }

    private static void LogHotkey(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "minict-voice.log"),
                $"{DateTime.Now:HH:mm:ss} [热键] {message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>
    /// 音源选择菜单：先列输出声卡回环，再列本机麦克风。
    ///
    /// 为什么两组都摆出来：远程控制软件把对端人声送进电脑有两条路，走哪条取决于软件实现，
    /// 用户在界面上完全看不出来。要么它注册一个虚拟麦克风，要么它把声音当普通音频播放出去
    /// （后者只有回环抓得到）。只给一组，就有一半的人怎么选都不对。
    /// </summary>
    private void ShowMicMenu()
    {
        var menu = new ContextMenuStrip();
        BuildSourceItems(menu.Items);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("重新检测设备", null, (_, _) => RefreshStatus()));

        menu.Show(_lblMic, new Point(0, _lblMic.Height));
    }

    private void ConfigureRow(Label label, int top, Color color, float size, FontStyle style)
    {
        label.Location = new Point(30, top);
        label.AutoSize = true;
        label.ForeColor = color;
        label.Font = new Font("Microsoft YaHei UI", size, style);
        Controls.Add(label);
    }

    private void FillMicMenu(ToolStripMenuItem parent)
    {
        parent.DropDownItems.Clear();
        BuildSourceItems(parent.DropDownItems);
    }

    /// <summary>两组音源：输出声卡回环 + 本机麦克风。托盘菜单和状态行共用。</summary>
    private void BuildSourceItems(ToolStripItemCollection items)
    {
        var all = VoiceSource.All();
        var loops = all.Where(s => s.IsLoopback).ToList();
        var mics = all.Where(s => !s.IsLoopback).ToList();

        if (loops.Count > 0)
        {
            items.Add(new ToolStripMenuItem("输出声卡 —— 抓远程软件正在播放的声音") { Enabled = false });

            foreach (var s in loops)
            {
                var item = new ToolStripMenuItem(s.Name + "   · 回环")
                {
                    Checked = _voice.IsLoopbackSource && s.Name == _voice.MicName,
                    CheckOnClick = false
                };
                var captured = s;
                item.Click += (_, _) =>
                {
                    SelectSource(captured);
                    RefreshStatus();
                };
                items.Add(item);
            }

            items.Add(new ToolStripSeparator());
        }

        items.Add(new ToolStripMenuItem("本机麦克风 —— 含远程软件的虚拟麦克风") { Enabled = false });

        foreach (var s in mics)
        {
            string tag = MicSelector.IsRemoteMic(s.Name)
                ? "   · 远端人声"
                : s.Virtual ? "   · 虚拟" : "";

            var item = new ToolStripMenuItem(s.Name + tag)
            {
                Checked = !_voice.IsLoopbackSource && s.Name == _voice.MicName,
                CheckOnClick = false
            };
            var captured = s;
            item.Click += (_, _) =>
            {
                SelectSource(captured);
                RefreshStatus();
            };
            items.Add(item);
        }

        if (mics.Count == 0)
            items.Add(new ToolStripMenuItem("没有找到录音设备") { Enabled = false });
    }

    /// <summary>
    /// 切换音源。选了回环就顺带把「手机按住时用电脑这头的音源」勾上——
    /// 不勾的话手机会把自己麦克风的声音推上来，回环白选，用户只会看到"没反应"。
    /// 勾完仍可手动取消，这里只是把必踩的坑填掉。
    /// </summary>
    private void SelectSource(VoiceSource source)
    {
        _voice.SetSource(source);

        if (source.IsLoopback && !_mnForceLocal.Checked)
        {
            _mnForceLocal.Checked = true;
            _voice.ForceLocalMic = true;
            AgentConfig.Set("voice.local", "1");
            LogHotkey("选回环音源，已自动切到「手机按住时用电脑这头的音源」");
        }

        // 提示行里写着正在用哪个音源，换完必须刷新
        UpdateHotkeyHint();
    }

    private void RefreshStatus()
    {
        _lblDevice.Text = Environment.MachineName;
        _lblAddress.Text = $"{_beacon.LocalAddress}:{TcpPort}   ·   UDP 发现 {DiscoveryBeacon.DiscoveryPort}";

        int clients = _pump.SinkCount;
        _lblStatus.Text = clients == 0
            ? "等待手机连接…"
            : $"已连接 {clients} 台主控端" + (_chkAllow.Checked ? "（可控制）" : "（仅观看）");

        _lblPerf.Text = clients == 0
            ? $"采集分辨率 {_source.SourceWidth}×{_source.SourceHeight}   ·   {_source.LevelText}"
            : $"{_pump.MeasuredFps:F1} fps   ·   每帧 {_pump.LastFrameBytes / 1024} KB   ·   {_source.LevelText}";

        // 掉到 GDI 一定要让人看见原因：多半是投屏/录屏软件把 DXGI 的四路占满了
        var note = _source.CaptureNote;
        if (note is not null && clients > 0)
            _lblPerf.Text += "   ·   DXGI 不可用，已退回慢速抓屏";

        var voiceState = _voice.IsActive ? " · 正在听" : "";
        _lblVoice.Text = $"语音识别：{_voice.EngineName}{voiceState}";

        // 识别失败时直接把原因写在麦克风那一行，用户在电脑前就能看到是哪一步不对
        if (_voice.LastFailed && _voice.LastMessage.Length > 0)
        {
            _lblMic.Text = _voice.LastMessage;
            _lblMic.ForeColor = Color.FromArgb(190, 40, 40);
        }
        else if (_voice.IsActive)
        {
            _lblMic.Text = $"音源：{_voice.SourceName}   ·   正在听…" +
                           (_hotkeyRecording ? "（快捷键）" : "");
            _lblMic.ForeColor = Color.FromArgb(37, 99, 235);
        }
        else if (_voice.ForceLocalMic)
        {
            _lblMic.Text = $"音源：{_voice.SourceLabel}";
            _lblMic.ForeColor = Color.FromArgb(113, 113, 122);
        }
        else
        {
            // 手机没连时，本机热键走的就是下面这个音源。两件事都写出来，
            // 否则用户选了回环却看到"手机麦克风"，会以为选择没生效。
            _lblMic.Text = $"音源：手机麦克风   ·   本机热键：{_voice.SourceLabel}";
            _lblMic.ForeColor = Color.FromArgb(113, 113, 122);
        }

        // 按钮文字跟着实际状态走：手机那边按住说话时，这里也要显示"正在听"
        _btnVoiceTest.Text = _voice.IsActive ? "结束（说话）" : "试一下语音";
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void RestartElevated()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            ExitApp();
        }
        catch (Exception ex)
        {
            MessageBox.Show("提权失败：" + ex.Message, "Minict", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ExitApp()
    {
        _realExit = true;
        _uiTimer.Stop();

        // 不注销的话，进程退出后这个组合键仍被系统记着（句柄释放会回收，
        // 但显式点掉更稳），重新启动时就会出现"注册被占用"的假象。
        _watchRelease = false;
        _hotkeyRecording = false;
        UnregisterVoiceHotkey();

        _tray.Visible = false;
        _server.Dispose();
        _beacon.Dispose();
        _voice.Dispose();
        _pump.Dispose();
        Close();
        Application.Exit();
    }

    private void BeginInvokeSafe(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(action);
        }
        catch { }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void LogStartup()
    {
        Debug.WriteLine($"[minict] listening tcp:{TcpPort} discovery-udp:{DiscoveryBeacon.DiscoveryPort} addr={_beacon.LocalAddress} admin={IsElevated()}");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UnregisterVoiceHotkey();
            _watchRelease = false;
            _hotkeyRecording = false;
            _tray?.Dispose();
            _uiTimer?.Dispose();
        }
        base.Dispose(disposing);
    }
}
