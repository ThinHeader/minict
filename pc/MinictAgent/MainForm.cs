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
    private readonly ToolStripMenuItem _mnForceLocal = new("用本机麦克风识别");
    private readonly NotifyIcon _tray;
    private bool _realExit;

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

        _mnForceLocal.CheckOnClick = true;
        _mnForceLocal.Checked = _voice.ForceLocalMic;
        _mnForceLocal.ToolTipText = "默认用手机麦克风（就在嘴边）。勾上则忽略手机音频，改用这台电脑的录音设备。";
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
        _lblMic.Text = $"麦克风：{_voice.MicName}";
        _lblMic.Cursor = Cursors.Hand;
        _lblMic.Click += (_, _) => ShowMicMenu();

        var micTip = new ToolTip();
        micTip.SetToolTip(_lblMic, "点击切换录音设备");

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
            _btnVoiceTest.Text = "试一下语音";
        }
        else
        {
            _voice.Start();
            _btnVoiceTest.Text = _voice.IsActive ? "结束（说话）" : "试一下语音";
        }
    }

    /// <summary>录音设备选择菜单。虚拟声卡必须能手动排除，否则永远是"没听清"。</summary>
    private void ShowMicMenu()
    {
        var devices = MicSelector.All();
        var menu = new ContextMenuStrip();

        if (devices.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem("没有找到录音设备") { Enabled = false });
        }

        foreach (var d in devices)
        {
            var text = d.Virtual ? d.Name + "（虚拟，采不到人声）" : d.Name;
            var item = new ToolStripMenuItem(text)
            {
                Checked = d.Name == _voice.MicName,
                CheckOnClick = false
            };
            var captured = d;
            item.Click += (_, _) =>
            {
                _voice.SetDevice(captured.Index, captured.Name);
                RefreshStatus();
            };
            menu.Items.Add(item);
        }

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

        foreach (var d in MicSelector.All())
        {
            var text = d.Virtual ? d.Name + "（虚拟，采不到人声）" : d.Name;
            var item = new ToolStripMenuItem(text) { Checked = d.Name == _voice.MicName };
            var captured = d;
            item.Click += (_, _) =>
            {
                _voice.SetDevice(captured.Index, captured.Name);
                RefreshStatus();
            };
            parent.DropDownItems.Add(item);
        }

        if (parent.DropDownItems.Count == 0)
            parent.DropDownItems.Add(new ToolStripMenuItem("没有找到录音设备") { Enabled = false });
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
            _lblMic.Text = $"音源：{_voice.SourceName}   ·   正在听…";
            _lblMic.ForeColor = Color.FromArgb(37, 99, 235);
        }
        else if (_voice.ForceLocalMic)
        {
            var sel = MicSelector.IsVirtual(_voice.MicName) ? "（虚拟设备，采不到人声）" : "";
            _lblMic.Text = $"音源：本机麦克风 · {_voice.MicName}{sel}";
            _lblMic.ForeColor = Color.FromArgb(113, 113, 122);
        }
        else
        {
            _lblMic.Text = "音源：手机麦克风（按住说话，走局域网传到本机识别）";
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
            _tray?.Dispose();
            _uiTimer?.Dispose();
        }
        base.Dispose(disposing);
    }
}
