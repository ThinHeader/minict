using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MinictAgent;

internal sealed class SessionOptions
{
    public ushort Port { get; set; } = 47821;
}

/// <summary>一条主控端连接。发送与接收各占一个线程，互不阻塞。</summary>
internal sealed class Session : IFrameSink
{
    private readonly TcpClient _client;
    private readonly FramePump _pump;
    private readonly SessionServer _server;
    private readonly NetworkStream _stream;

    private byte[]? _pendingFrame;
    private Thread? _sendThread;
    private Thread? _recvThread;
    private volatile bool _running;

    /// <summary>
    /// 控制消息队列（PONG / 状态 / 语音结果 / 窗口清单）。
    ///
    /// 以前是「谁要发谁拿 _writeLock 直接写 socket」。看着简单，实际有个要命的
    /// 耦合：发送线程写一帧 224KB 时持着这把锁，手机那头接收窗口一满，写就阻塞，
    /// 接收线程回 PONG 也跟着卡住 —— 而接收线程同时还在处理触摸事件。
    /// 于是每 3 秒一次心跳就可能让鼠标卡一下，之后一堆积压的事件再集中爆发。
    ///
    /// 现在所有出站数据都只进队列，唯一写 socket 的是发送线程，谁都不会被写阻塞。
    /// </summary>
    private readonly Queue<(byte Type, byte[] Payload)> _outbox = new();

    /// <summary>队列里或发送线程手上有没有东西，用它叫醒发送线程。</summary>
    private readonly AutoResetEvent _wake = new(false);

    public string Remote { get; }
    public string DeviceName { get; private set; } = "unknown";

    /// <summary>
    /// 最近一次收到手机端任何数据的时间。手机端每 3 秒发一次心跳，
    /// 所以这个数超过十几秒没动，基本可以断定那条连接已经死了 ——
    /// Wi-Fi 掉线、息屏、进程被杀都可能不发 FIN，接收线程会永远阻塞在
    /// Read 上，session 就成了僵尸，一直占着「已连接 X 台」的名额。
    /// 回收线程靠它判断生死。
    /// </summary>
    private long _lastRecv = Environment.TickCount64;

    /// <summary>这条连接已经静默了多少毫秒。</summary>
    public long IdleMs => Environment.TickCount64 - Volatile.Read(ref _lastRecv);

    public void SetDeviceName(string name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            DeviceName = name.Trim();
    }

    public Session(TcpClient client, FramePump pump, SessionServer server)
    {
        _client = client;
        _pump = pump;
        _server = server;
        _stream = client.GetStream();
        Remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
    }

    public void Start()
    {
        _running = true;
        _sendThread = new Thread(SendLoop) { IsBackground = true, Name = "minict-send" };
        _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "minict-recv" };
        _sendThread.Start();
        _recvThread.Start();
    }

    public void PostFrame(byte[] jpeg)
    {
        // 只保留最新一帧。上一帧还没发出去就被替换掉是正常的：
        // 远控要的是「最新那一刻」，中间帧没有价值，排队只会越用越滞后。
        //
        // 但 H.264 不能这么丢：P 帧引用上一帧，中间少一帧，后面的帧就全解错了，
        // 表现是画面糊成一片直到下一个 IDR。所以丢帧之后立刻要一个关键帧，
        // 让参考链重新接上。
        var dropped = Interlocked.Exchange(ref _pendingFrame, jpeg);
        if (dropped is not null && _pump.Source.H264Enabled)
            _pump.Source.RequestKeyFrame();
        _wake.Set();
    }

    /// <summary>
    /// 所有出站数据的唯一入口。只入队，绝不碰 socket —— 任何线程都可以随手调，
    /// 包括接收线程（回 PONG）和线程池（语音识别结果）。
    /// </summary>
    public void Send(byte type, ReadOnlySpan<byte> payload)
    {
        if (!_running) return;

        lock (_outbox)
        {
            // 状态包只留最后一个：网络堵的时候积压 20 个 fps 数字毫无意义
            if (type == MsgType.Stats && _outbox.Count > 0 && _outbox.Last().Type == MsgType.Stats)
            {
                var arr = _outbox.ToArray();
                _outbox.Clear();
                foreach (var item in arr)
                    if (item.Type != MsgType.Stats) _outbox.Enqueue(item);
            }

            // 音频和视频不一样：滞后没有意义，宁可出声断续也别让声音晚半拍。
            // 队列里已经攒了 4 个音频包说明写不动了，这包丢掉。
            if (type == MsgType.Audio)
            {
                int audio = 0;
                foreach (var item in _outbox)
                    if (item.Type == MsgType.Audio) audio++;
                if (audio >= 4) return;
            }

            _outbox.Enqueue((type, payload.ToArray()));
        }

        _wake.Set();
    }

    public void SendText(byte type, string text) => Send(type, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// 直接写、不进队列。**只允许握手阶段用**：那时候写线程还没起来，
    /// 而且调用方就是 accept 线程本身，不存在并发。
    /// 走普通 Send 的话会被入队，而写线程要 Start() 之后才存在，
    /// 于是 HELLO_ACK 永远发不出去——手机端握手直接失败。
    /// </summary>
    public void SendTextDirect(byte type, string text)
        => FrameCodec.Write(_stream, type, Encoding.UTF8.GetBytes(text));

    private void SendLoop()
    {
        var statsTimer = Stopwatch.StartNew();
        try
        {
            while (_running)
            {
                // 先把控制消息全部清掉再发帧：一帧 224KB 要写 20ms 以上，
                // 让 PONG 排在它后面就是白白多几十毫秒往返。
                bool wrote = false;
                while (_running)
                {
                    (byte Type, byte[] Payload) item;
                    lock (_outbox)
                    {
                        if (_outbox.Count == 0) break;
                        item = _outbox.Dequeue();
                    }
                    FrameCodec.Write(_stream, item.Type, item.Payload);
                    wrote = true;
                }

                var frame = Interlocked.Exchange(ref _pendingFrame, null);
                if (frame is not null)
                {
                    var t = Stopwatch.StartNew();
                    FrameCodec.Write(_stream, MsgType.Video, frame);
                    t.Stop();

                    // 把「写一帧花了多久」回报给降档器。这是唯一能反映
                    // 「手机那头跟不跟得上、Wi-Fi 有没有堵」的信号。
                    _pump.ReportSendCost(t.ElapsedMilliseconds);
                    wrote = true;
                }

                if (statsTimer.ElapsedMilliseconds >= 2000)
                {
                    statsTimer.Restart();
                    var stats = $"{{\"fps\":{_pump.MeasuredFps:F1},\"kb\":{_pump.LastFrameBytes / 1024},\"clients\":{_pump.SinkCount},\"level\":\"{_pump.Source.LevelText}\"}}";
                    SendText(MsgType.Stats, stats);
                }

                if (!wrote)
                    _wake.WaitOne(20);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[session] send loop ended: " + ex.Message);
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "minict-session.log"), $"{DateTime.Now:HH:mm:ss.fff} SEND LOOP: {ex}{Environment.NewLine}"); } catch { }
        }
        finally
        {
            Close();
        }
    }

    private void RecvLoop()
    {
        try
        {
            while (_running)
            {
                if (!FrameCodec.TryRead(_stream, out byte type, out byte[] payload))
                    break;

                Volatile.Write(ref _lastRecv, Environment.TickCount64);
                Handle(type, payload);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[session] recv loop ended: " + ex.Message);
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "minict-session.log"), $"{DateTime.Now:HH:mm:ss.fff} RECV LOOP: {ex}{Environment.NewLine}"); } catch { }
        }
        finally
        {
            Close();
        }
    }

    private void Handle(byte type, byte[] payload)
    {
        switch (type)
        {
            case MsgType.Mouse when payload.Length >= 6:
            {
                if (!_server.AllowControl) return;
                ushort nx = (ushort)((payload[0] << 8) | payload[1]);
                ushort ny = (ushort)((payload[2] << 8) | payload[3]);
                byte action = payload[4];
                byte button = payload[5];
                if (action == 0)
                    InputInjector.MouseMove(nx, ny);
                else
                {
                    InputInjector.MouseButton(nx, ny, button, action == 1);
                    InputState.SetButton(button, action == 1);
                }

                // 输入会让桌面变，叫采集线程立刻出一帧，别等下一拍。
                // 这是「点了马上有反应」的关键：原来的固定节拍最坏要白等 33ms。
                _pump.Kick();
                break;
            }

            case MsgType.Wheel when payload.Length >= 2:
            {
                if (!_server.AllowControl) return;
                short delta = (short)((payload[0] << 8) | payload[1]);
                InputInjector.Wheel(delta);
                _pump.Kick();
                break;
            }

            case MsgType.Key when payload.Length >= 3:
            {
                if (!_server.AllowControl) return;
                ushort vk = (ushort)((payload[0] << 8) | payload[1]);
                InputInjector.Key(vk, payload[2] != 0);
                InputState.SetKey(vk, payload[2] != 0);
                _pump.Kick();
                break;
            }

            case MsgType.Text:
            {
                if (!_server.AllowControl) return;
                var text = Encoding.UTF8.GetString(payload);
                InputInjector.PasteText(text);
                _pump.Kick();
                break;
            }

            case MsgType.ListWindows:
            {
                if (!_server.AllowControl) return;
                // 枚举要逐个取进程名，可能几十毫秒；不能占着接收线程，
                // 否则这期间的画面帧和输入全部积压。
                _ = Task.Run(() =>
                {
                    try
                    {
                        var entries = WindowList.Enumerate();
                        Send(MsgType.WindowList, WindowList.Encode(entries));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[win] 枚举失败: " + ex.Message);
                        Send(MsgType.WindowList, Array.Empty<byte>());
                    }
                });
                break;
            }

            case MsgType.ActivateWindow when payload.Length >= 4:
            {
                if (!_server.AllowControl) return;
                uint hwnd = ((uint)payload[0] << 24) | ((uint)payload[1] << 16) |
                            ((uint)payload[2] << 8) | payload[3];
                // 抢前台带 Sleep 和挂靠，放到线程池避免卡住接收
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (!WindowList.Activate(hwnd))
                            Debug.WriteLine($"[win] 切窗失败 hwnd=0x{hwnd:X}");
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("[win] 切窗异常: " + ex.Message);
                    }
                });
                break;
            }

            case MsgType.VoiceStart:
            {
                if (!_server.AllowControl) return;
                bool fromPhone = false;
                if (payload.Length > 0)
                {
                    var src = Encoding.UTF8.GetString(payload).Trim();
                    fromPhone = src.Equals("phone", StringComparison.OrdinalIgnoreCase);
                }
                _server.StartVoice(this, fromPhone);
                break;
            }

            case MsgType.VoiceAudio:
            {
                // 音频是高频率小包，只在自己持有麦克风时接收
                _server.FeedVoice(this, payload);
                break;
            }

            case MsgType.VoiceStop:
            {
                _server.StopVoice(this);
                break;
            }

            case MsgType.Ping:
                // 原样回显：主控端在 payload 里放了自己的时钟，拿回来就能算出一个
                // 干净的往返时间。以前回的是空包，只能证明「通」，量不出「多快」。
                Send(MsgType.Pong, payload);
                break;

            case MsgType.RequestIdr:
                // 手机端丢参考帧了（切后台回来、丢包），让它下帧拿到 IDR 而不是等 GOP
                _server.RequestKeyFrame();
                break;
        }
    }

    public void Close()
    {
        if (!_running) return;
        _running = false;

        // 断线时把还按着的键和鼠标键全部松开。
        // 手机端在锁屏、切后台、Wi-Fi 瞬断时都可能来不及发 UP，
        // 电脑那头就一直是「Ctrl 按着」「鼠标左键按着」，用户以为程序坏了。
        InputState.ReleaseAll();

        _pump.RemoveSink(this);
        try { _client.Close(); } catch { }
        _wake.Set();
        _server.OnSessionClosed(this);
    }

    public void Dispose()
    {
        _running = false;
        try { _client.Close(); } catch { }
        _wake.Set();
    }
}

internal sealed class SessionServer : IDisposable
{
    private readonly SessionOptions _options;
    private readonly FramePump _pump;
    private readonly List<Session> _sessions = new();
    private readonly AudioStreamService _audio = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private Thread? _reaper;
    private volatile bool _running;

    /// <summary>麦克风是独占资源，同一时刻只让一台主控端说话。</summary>
    private Session? _voiceOwner;

    /// <summary>
    /// 这一句语音的发起者。识别的结果要 1 秒后才回来，那时 _voiceOwner 已经清空了，
    /// 所以得单独记住是谁按的——否则手机端永远收不到 VOICE_FINAL。
    /// </summary>
    private Session? _voiceSession;

    public event Action? Changed;

    public bool AllowControl { get; set; } = true;

    /// <summary>手机端要一个 IDR。转给采集泵，下一帧编成关键帧。</summary>
    public void RequestKeyFrame() => _pump.Source.RequestKeyFrame();

    /// <summary>
    /// 把一块 PCM 推给所有连着的主控端。音频走每条 Session 的发送队列，
    /// 和视频共用写线程 —— 顺序天然有保障，也不需要第二把锁。
    /// </summary>
    private void BroadcastAudio(byte[] chunk)
    {
        Session[] snapshot;
        lock (_sessions) snapshot = _sessions.ToArray();
        foreach (var s in snapshot)
            s.Send(MsgType.Audio, chunk);
    }

    /// <summary>有主控端就保证音频采集在跑；一个都没有就停。</summary>
    private void EnsureAudioStarted()
    {
        bool any;
        lock (_sessions) any = _sessions.Count > 0;
        if (any)
            _audio.Start(BroadcastAudio);
        else
            _audio.Stop();
    }

    public VoiceRecognizer Voice { get; }

    public int SessionCount
    {
        get { lock (_sessions) return _sessions.Count; }
    }

    public SessionServer(SessionOptions options, FramePump pump, VoiceRecognizer voice)
    {
        _options = options;
        _pump = pump;
        Voice = voice;

        // 先把 H.264 编码器建起来，握手时才能如实告诉手机端 enc=h264。
        // 失败也没关系，采集线程会继续用 JPEG，握手就报 jpeg。
        _pump.Source.PrepareEncoder();

        // 音频设备也要提前探测：握手 ACK 里要报采样率和声道数，手机端按它建播放器
        _audio.Prepare();

        // 现在的引擎是非流式（SenseVoice），松手才出整段文字，没有中间结果。
        // 手机端不需要改：它只是收不到 VOICE_PARTIAL 而已。
        Voice.Final += text =>
        {
            var caller = Interlocked.Exchange(ref _voiceSession, null);
            caller?.SendText(MsgType.VoiceFinal, text);
            if (!string.IsNullOrWhiteSpace(text))
                InputInjector.PasteText(text);
        };
        Voice.Failed += message =>
        {
            var caller = Interlocked.Exchange(ref _voiceSession, null);
            caller?.SendText(MsgType.VoiceError, message);
        };
    }

    internal void StartVoice(Session session, bool fromPhone)
    {
        if (!AllowControl) return;

        // 抢麦：后按的顶掉先按的，避免两个手机互相打断
        _voiceOwner = session;
        _voiceSession = session;

        // 默认吃手机麦克风：手机就在嘴边，桌面麦经常根本收不到人声。
        //
        // ForceLocalMic 打开时忽略手机送来的音频，改用被控端自己选的音源。
        // 这是"走远程应用的声卡"的关键：人在手机旁边，按不到电脑键盘的热键，
        // 只能靠手机按住说话来触发，音频却要走被控端的回环或虚拟麦克风。
        // 手机照样会推 VOICE_AUDIO，但 FeedRemote 在非远端模式下直接丢弃。
        if (fromPhone && !Voice.ForceLocalMic)
            Voice.StartRemote();
        else
            Voice.Start();
    }

    /// <summary>
    /// 被控端本地（快捷键 / 界面上那个按钮）要说话，先把手机那一路踢开。
    ///
    /// 必须清掉 _voiceOwner：手机那边松手时会发 VOICE_STOP，而 StopVoice 只认
    /// _voiceOwner——不清的话，手机松手会把本机刚开口的这句直接截断，
    /// 表现是"按了快捷键，说了半句，只有前两个字上屏"。
    /// _voiceSession 一起清掉，免得识别结果还往手机发一份。
    /// </summary>
    internal void ClaimLocalVoice()
    {
        Interlocked.Exchange(ref _voiceOwner, null);
        Interlocked.Exchange(ref _voiceSession, null);
    }

    /// <summary>主控端推上来的 PCM，只有当前持有麦克风的那台能喂进来。</summary>
    internal void FeedVoice(Session session, byte[] pcm)
    {
        if (!ReferenceEquals(_voiceOwner, session)) return;
        Voice.FeedRemote(pcm);
    }

    internal void StopVoice(Session session)
    {
        if (!ReferenceEquals(_voiceOwner, session)) return;
        Voice.Stop();
        _voiceOwner = null;
    }

    public void Start()
    {
        if (_running) return;

        _listener = new TcpListener(IPAddress.Any, _options.Port);
        _listener.Start();
        _running = true;

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "minict-accept" };
        _acceptThread.Start();

        // 僵尸回收。手机端每 3 秒一次心跳，15 秒毫无动静的连接必然已经死了，
        // 只是没发 FIN（Wi-Fi 掉线、息屏、进程被杀都会这样），接收线程还傻等在
        // Read 上。以前没有任何回收，这些僵尸越攒越多，托盘显示「已连接 12 台」
        // 实际一台都没有。强制关掉 socket，收发线程会立刻带着异常退出。
        _reaper = new Thread(ReapLoop) { IsBackground = true, Name = "minict-reaper" };
        _reaper.Start();
    }

    /// <summary>静默超过这个时长且没有任何收包的连接视为已死。</summary>
    private static readonly long ZombieAfterMs = 15_000;

    private void ReapLoop()
    {
        while (_running)
        {
            Session[] snapshot;
            lock (_sessions) snapshot = _sessions.ToArray();

            foreach (var s in snapshot)
            {
                if (s.IdleMs < ZombieAfterMs) continue;
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "minict-session.log"),
                        $"{DateTime.Now:HH:mm:ss.fff} REAP zombie: {s.Remote} \"{s.DeviceName}\" idle {(s.IdleMs / 1000.0):F1}s{Environment.NewLine}");
                }
                catch { }
                s.Close();
            }

            Thread.Sleep(3000);
        }
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            TcpClient client;
            try
            {
                client = _listener!.AcceptTcpClient();
            }
            catch
            {
                if (!_running) break;
                continue;
            }

            try
            {
                FrameCodec.ConfigureLowLatency(client.Client);
                client.NoDelay = true;

                // 手机那头要是彻底不收数据（息屏、Wi-Fi 挂掉但没断开），
                // 写 socket 会一直阻塞，这条连接就成了僵尸：画面不动，
                // 但接收线程还在等，用户以为程序卡死。给写设个上限，
                // 超时说明流已经不可用，直接断线重连比挂着强。
                client.SendTimeout = 5000;

                var session = new Session(client, _pump, this);

                // 握手：必须在一秒内发 HELLO，否则踢掉
                client.ReceiveTimeout = 5000;
                if (!FrameCodec.TryRead(client.GetStream(), out byte type, out byte[] payload) || type != MsgType.Hello)
                {
                    client.Close();
                    continue;
                }

                // 关键：握手用完必须清掉超时。
                // 保留 5000ms 的话，手机端静默 5 秒（没人触屏）就会让 Read 抛超时异常，
                // RecvLoop 顺手 Close 掉整条连接——画面冻结在最后一帧、鼠标键盘全部失灵。
                client.ReceiveTimeout = 0;

                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("device", out var dev))
                        session.SetDeviceName(dev.GetString() ?? "unknown");
                }
                catch { }

                var audioJson = _audio.Available
                    ? $",\"audio\":{{\"sr\":{_audio.SampleRate},\"ch\":{_audio.Channels}}}"
                    : "";
                var ack = $"{{\"name\":{Quote(Environment.MachineName)},\"w\":{_pump.Source.SourceWidth},\"h\":{_pump.Source.SourceHeight},\"enc\":\"{_pump.Source.EncoderName}\",\"fps\":{_pump.Source.TargetFps}{audioJson}}}";
                session.SendTextDirect(MsgType.HelloAck, ack);

                // 新客户端第一帧必须是 IDR，否则它没有参考帧，解出来是花屏
                if (_pump.Source.H264Enabled) _pump.Source.RequestKeyFrame();

                lock (_sessions) _sessions.Add(session);

                // 第一台主控端连上来才开音频采集，最后一台走了就停：
                // 没人听的时候让 WASAPI 白跑没有意义。
                // 注意这要在 session.Start() 之后 —— 音频失败绝不能拖累刚握完手的连接
                try { EnsureAudioStarted(); } catch { }

                // 先起收发线程，再把 session 挂到采集泵上：
                // 反过来的话，第一帧可能在写线程存在之前就塞进 _pendingFrame，
                // 白白占着内存，也让「谁先到」变得不确定。
                session.Start();
                _pump.AddSink(session);

                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[accept] " + ex.Message);
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "minict-session.log"), $"{DateTime.Now:HH:mm:ss.fff} ACCEPT: {ex}{Environment.NewLine}"); } catch { }
                try { client.Close(); } catch { }
            }
        }
    }

    private static string Quote(string s) => System.Text.Json.JsonSerializer.Serialize(s);

    internal void OnSessionClosed(Session session)
    {
        lock (_sessions) _sessions.Remove(session);

        // 断线的那台如果正在说话，立刻收麦，不然麦克风一直占用
        if (ReferenceEquals(_voiceOwner, session))
        {
            _voiceOwner = null;
            Voice.Stop();
        }

        EnsureAudioStarted();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
        _audio.Dispose();

        Session[] snapshot;
        lock (_sessions) snapshot = _sessions.ToArray();
        foreach (var s in snapshot)
            s.Dispose();

        lock (_sessions) _sessions.Clear();
    }
}
