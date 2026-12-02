using System.Diagnostics;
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
    /// 发送线程推视频帧、接收线程回 PONG，两个线程会同时写同一条流。
    /// 不加锁的话帧头和数据会交错，主控端直接解析成 bad magic 断线。
    /// </summary>
    private readonly object _writeLock = new();

    public string Remote { get; }
    public string DeviceName { get; private set; } = "unknown";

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

    public void PostFrame(byte[] jpeg) => Interlocked.Exchange(ref _pendingFrame, jpeg);

    /// <summary>所有出站帧的唯一出口。</summary>
    public void Send(byte type, ReadOnlySpan<byte> payload)
    {
        lock (_writeLock)
        {
            FrameCodec.Write(_stream, type, payload);
            _stream.Flush();
        }
    }

    public void SendText(byte type, string text) => Send(type, Encoding.UTF8.GetBytes(text));

    private void SendLoop()
    {
        var statsTimer = Stopwatch.StartNew();
        try
        {
            while (_running)
            {
                var frame = Interlocked.Exchange(ref _pendingFrame, null);
                if (frame is not null)
                {
                    Send(MsgType.Video, frame);
                }
                else
                {
                    Thread.Sleep(3);
                }

                if (statsTimer.ElapsedMilliseconds >= 2000)
                {
                    statsTimer.Restart();
                    var stats = $"{{\"fps\":{_pump.MeasuredFps:F1},\"kb\":{_pump.LastFrameBytes / 1024},\"clients\":{_pump.SinkCount},\"level\":\"{_pump.Source.LevelText}\"}}";
                    SendText(MsgType.Stats, stats);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[session] send loop ended: " + ex.Message);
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

                Handle(type, payload);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[session] recv loop ended: " + ex.Message);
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
                    InputInjector.MouseButton(nx, ny, button, action == 1);
                break;
            }

            case MsgType.Wheel when payload.Length >= 2:
            {
                if (!_server.AllowControl) return;
                short delta = (short)((payload[0] << 8) | payload[1]);
                InputInjector.Wheel(delta);
                break;
            }

            case MsgType.Key when payload.Length >= 3:
            {
                if (!_server.AllowControl) return;
                ushort vk = (ushort)((payload[0] << 8) | payload[1]);
                InputInjector.Key(vk, payload[2] != 0);
                break;
            }

            case MsgType.Text:
            {
                if (!_server.AllowControl) return;
                var text = Encoding.UTF8.GetString(payload);
                InputInjector.PasteText(text);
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
                Send(MsgType.Pong, ReadOnlySpan<byte>.Empty);
                break;
        }
    }

    public void Close()
    {
        if (!_running) return;
        _running = false;

        _pump.RemoveSink(this);
        try { _client.Close(); } catch { }
        _server.OnSessionClosed(this);
    }

    public void Dispose()
    {
        _running = false;
        try { _client.Close(); } catch { }
    }
}

internal sealed class SessionServer : IDisposable
{
    private readonly SessionOptions _options;
    private readonly FramePump _pump;
    private readonly List<Session> _sessions = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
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
        // ForceLocalMic 打开时忽略手机音频，改用本机录音设备。
        if (fromPhone && !Voice.ForceLocalMic)
            Voice.StartRemote();
        else
            Voice.Start();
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

                var ack = $"{{\"name\":{Quote(Environment.MachineName)},\"w\":{_pump.Source.SourceWidth},\"h\":{_pump.Source.SourceHeight},\"enc\":\"jpeg\",\"fps\":{_pump.Source.TargetFps}}}";
                session.SendText(MsgType.HelloAck, ack);

                lock (_sessions) _sessions.Add(session);
                _pump.AddSink(session);
                session.Start();

                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[accept] " + ex.Message);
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

        Changed?.Invoke();
    }

    public void Dispose()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }

        Session[] snapshot;
        lock (_sessions) snapshot = _sessions.ToArray();
        foreach (var s in snapshot)
            s.Dispose();

        lock (_sessions) _sessions.Clear();
    }
}
