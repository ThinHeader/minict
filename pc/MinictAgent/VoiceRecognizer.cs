using NAudio.CoreAudioApi;
using NAudio.Wave;
using SherpaOnnx;

namespace MinictAgent;

/// <summary>
/// 被控端语音识别（按住说话）。
///
/// 三种音频来源：
/// 1. <b>手机麦克风（默认）</b>——手机就在嘴边，一定收得到人声。音频走局域网送到本机，
///    识别仍在本机跑。这是主路径：真实场景里电脑可能没有麦克风、或者桌面麦离人三米远。
/// 2. <b>本机麦克风</b>——手机没给权限、或者想直接用电脑说话时的退路。
///    远程控制软件（UU远程/ToDesk）注册的虚拟麦克风也走这条，此时它是有用的。
/// 3. <b>输出声卡回环</b>——抓"这台电脑正在放什么"。远程软件如果把对端人声当普通音频播放，
///    只有这条路能拿到，录音设备列表里根本看不到它。
///
/// 为什么识别不放在手机上：国内大量安卓机没有系统语音服务，或者被厂商换成了
/// 必须联网登录的自家语音助手，主控端随时"找不到服务"。
/// 放在被控端，结果直接落到当前焦点窗口，音频也只在本机内网转一圈。
///
/// 引擎选 sherpa-onnx 而不是系统 SAPI：很多精简版/虚拟机 Windows 里 SAPI 只留下
/// 注册表 Token，对应 COM 类根本没注册，InstalledRecognizers() 能枚举，
/// 但一 new SpeechRecognitionEngine() 就抛 "not available on this system"。
/// sherpa-onnx 自带 native 运行时和模型，离线、CPU 可跑、10 倍实时。
/// </summary>
internal sealed class VoiceRecognizer : IDisposable
{
    // 没有 Partial（边说边出字）事件：换成的 SenseVoice 是非流式模型，
    // 必须看完整句才能解码。协议里的 VOICE_PARTIAL(0x32) 保留着，
    // 以后要接流式模型时再加回来，手机端不用改。
    public event Action<string>? Final;
    public event Action<string>? Failed;

    /// <summary>生命周期锁：只管 _mic / _active 的替换。绝不跨 StopRecording 持有。</summary>
    private readonly object _stateLock = new();

    /// <summary>音频锁：管 _pcm 的累积和快照。</summary>
    private readonly object _audioLock = new();

    private readonly string _modelDir;

    private OfflineRecognizer? _recognizer;
    private WaveInEvent? _mic;
    private VoiceOverlayForm? _overlay;

    // 回环采集的三个引用。MMDevice 和枚举器必须活到采集结束，
    // 提前释放会让 WASAPI 的音频客户端拿到失效的 COM 接口。
    private WasapiLoopbackCapture? _loopback;
    private MMDevice? _loopDevice;
    private MMDeviceEnumerator? _loopOwner;
    private Pcm16kConverter? _converter;

    /// <summary>
    /// 这一句累积的采样。非流式识别必须攒够整段才能解，
    /// 一句话按 10 秒算也就 160k 个 float（640KB），内存不是问题。
    /// </summary>
    private readonly List<float> _pcm = new();

    /// <summary>句子序号。解码放到线程池以后，用它丢弃上一句迟到的结果。</summary>
    private int _session;

    private volatile bool _active;
    private volatile bool _remote;
    private volatile bool _loading;
    private bool _collecting;
    private bool _disposed;
    private string _lastError = "";
    private int _level;

    // 一次说话期间的统计，用来区分"没数据""静音""说了但没识别出来"
    private int _peak;

    /// <summary>
    /// 判定"根本没收到人声"的峰值上限。
    ///
    /// 实测这台机器：安静房间底噪 35–60，对着内置麦说话时另一台机器同样只有几十，
    /// 外放 70% 音量才 96，正常近场说话 500–8000。
    /// 原来的阈值是 20，底噪永远高于它，于是每次都报"没有听清，再试一次"——
    /// 用户以为是识别不准，其实麦克风里根本没拾到人声。取 120 卡在底噪和人声之间。
    /// </summary>
    private const int NoiseFloor = 120;
    private long _samples;

    /// <summary>当前音源。麦克风设备或输出声卡回环，开录前由 StartCore 重新解析一次。</summary>
    private VoiceSource _source = new(VoiceSourceKind.Microphone, -1, "系统默认输入设备", false);

    /// <summary>上一次收到手机音频的时刻（TickCount64），看门狗用。</summary>
    private long _lastAudioAt;

    /// <summary>
    /// 看门狗：手机一直在按着、音频却停了 1.5 秒，就自动收麦。
    ///
    /// 手机端松手那一刻如果正好锁屏、切后台、Wi-Fi 瞬断，VOICE_STOP 就发不出来，
    /// 电脑这头会一直以为用户在说话：麦克风开着、浮窗挂着、后面所有语音请求都被顶掉。
    /// 这个状态不能靠对端保证，只能自己兜。
    /// </summary>
    private readonly System.Threading.Timer _watchdog;

    public bool IsReady { get; private set; }
    public bool IsActive => _active;

    /// <summary>当前这一句是不是在用手机麦克风。</summary>
    public bool IsRemote => _remote;

    public string EngineName { get; private set; } = "正在加载模型…";

    /// <summary>当前音源名，界面上要显示出来——否则用户永远不知道在录哪个设备。</summary>
    public string MicName => _source.Name;

    /// <summary>带类型的音源描述（"输出声卡回环 · 扬声器"），给状态行用。</summary>
    public string SourceLabel => _source.Label;

    /// <summary>当前音源是不是输出声卡回环。失败提示要按这个区分措辞。</summary>
    public bool IsLoopbackSource => _source.IsLoopback;

    /// <summary>
    /// 强制用本机麦克风。手机按住说话时如果打开这个，就忽略手机上传的音频。
    /// 给"电脑本来就有好麦克风"的场景留的开关，默认关闭。
    /// </summary>
    public bool ForceLocalMic { get; set; }

    /// <summary>当前实际音源，界面显示用。</summary>
    public string SourceName => _remote ? "手机麦克风" : _source.Label;

    /// <summary>上一次识别结果或错误，给界面用。</summary>
    public string LastMessage { get; private set; } = "";

    /// <summary>上一次是不是失败，界面据此决定用红色还是灰色显示。</summary>
    public bool LastFailed { get; private set; }

    public VoiceRecognizer(string modelDir)
    {
        _modelDir = modelDir;
        _source = VoiceSource.Resolve(AgentConfig.Get("mic"));
        _watchdog = new System.Threading.Timer(_ => CheckWatchdog(), null, 600, 400);
        Log($"本机音源: {_source.Label}");
    }

    /// <summary>手机那头没声了就收麦。本机麦克风不走这条（驱动回调没有包的概念）。</summary>
    private void CheckWatchdog()
    {
        if (_disposed || !_active || !_remote) return;

        long idle = Environment.TickCount64 - Volatile.Read(ref _lastAudioAt);
        if (idle < 1500) return;

        Log($"手机音频中断 {idle}ms，自动收麦");
        Stop();
    }

    internal static void Log(string message)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "minict-voice.log");
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>切换音源并记住选择。麦克风和输出回环都走这里。</summary>
    public void SetSource(VoiceSource source)
    {
        _source = source;
        AgentConfig.Set("mic", source.Persist);
        Log($"切换音源: {source.Label}");
    }

    /// <summary>
    /// 模型加载要几秒，必须放后台，否则第一句话按下去要干等。
    /// 程序启动就预热，等用户第一次按住时已经准备好了。
    /// </summary>
    public void WarmUp()
    {
        if (_loading || IsReady || _disposed) return;
        _loading = true;

        Task.Run(() =>
        {
            try
            {
                var model = Path.Combine(_modelDir, "model.int8.onnx");
                var tokens = Path.Combine(_modelDir, "tokens.txt");

                foreach (var f in new[] { model, tokens })
                {
                    if (!File.Exists(f))
                    {
                        _lastError = "缺少语音模型文件：" + Path.GetFileName(f);
                        Log(_lastError + "  目录=" + _modelDir);
                        EngineName = "模型缺失";
                        return;
                    }
                }

                var config = new OfflineRecognizerConfig();
                config.FeatConfig.SampleRate = 16000;
                config.FeatConfig.FeatureDim = 80;
                config.ModelConfig.SenseVoice.Model = model;
                // auto = 让它自己判中/英/日/韩/粤。技术词夹英文时不会硬翻成中文谐音。
                config.ModelConfig.SenseVoice.Language = "auto";
                // 加逆文本规整：数字、日期会出成「2024 年 3 月」而不是逐字
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                config.ModelConfig.Tokens = tokens;
                config.ModelConfig.NumThreads = 2;
                config.ModelConfig.Provider = "cpu";
                config.ModelConfig.Debug = 0;

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rec = new OfflineRecognizer(config);
                sw.Stop();

                lock (_audioLock)
                {
                    _recognizer = rec;
                }

                IsReady = true;
                EngineName = $"sherpa-onnx SenseVoice · 加载 {sw.ElapsedMilliseconds}ms";

                Log($"模型加载完成 {sw.ElapsedMilliseconds}ms, 目录={_modelDir}");

                // 紧接着跑一次「空解码」。
                // ONNX Runtime 的算子是在第一次 Decode 时才真正建起来的，
                // 实测第一次要 377ms，第二次同样长度只要 160ms。
                // 不预热的话，用户的第一句话永远比后面慢一倍——而他只会觉得「这功能很慢」。
                var warm = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var s = rec.CreateStream();
                    s.AcceptWaveform(16000, new float[16000]); // 1 秒静音
                    rec.Decode(s);
                    _ = s.Result.Text;
                    Log($"预热解码 {warm.ElapsedMilliseconds}ms");
                }
                catch (Exception ex)
                {
                    Log("预热失败（不影响使用）: " + ex.Message);
                }
            }
            catch (Exception ex)
            {
                _lastError = $"模型加载失败：{ex.GetType().Name} {ex.Message}";
                EngineName = "模型加载失败";
                Log(_lastError);
            }
            finally
            {
                _loading = false;
            }
        });
    }

    /// <summary>本机麦克风开始识别（界面上的"试一下语音"按钮、或手机没权限时的退路）。</summary>
    public void Start() => StartCore(false);

    /// <summary>手机麦克风开始识别：不开本机录音设备，等主控端把 PCM 推上来。</summary>
    public void StartRemote() => StartCore(true);

    private void StartCore(bool remote)
    {
        if (_disposed) return;

        if (!IsReady)
        {
            Fail(string.IsNullOrEmpty(_lastError) ? "语音模型还在加载，稍等一下再说" : _lastError);
            return;
        }

        if (_active) Stop();

        WaveInEvent? mic = null;
        WasapiLoopbackCapture? loop = null;
        MMDevice? loopDevice = null;
        MMDeviceEnumerator? loopOwner = null;
        Pcm16kConverter? converter = null;

        if (!remote)
        {
            // 设备可能在两次说话之间被拔掉、改名或重排，每次开录都重新解析一次。
            // 回环尤其要注意：输出设备的索引会随插拔变化，按名字重新解析才不会录到别处。
            string? saved = AgentConfig.Get("mic");
            if (!string.IsNullOrWhiteSpace(saved))
            {
                _source = VoiceSource.Resolve(saved);
            }
            else
            {
                // 用户没手选过，就跟系统默认走——而且每次都重新读。
                //
                // 不能只在启动时读一次：UU远程 / ToDesk 在会话建立时把自己设成默认录音设备，
                // 断开时再还原。程序开机自启、人晚些才连上远程，启动时读到的就是板载麦克风，
                // 之后一直用它，于是"remote 连上了但依然没声音"。
                var fresh = VoiceSource.DefaultMicrophone();
                if (fresh.Index != _source.Index ||
                    !string.Equals(fresh.Name, _source.Name, StringComparison.Ordinal))
                {
                    Log($"系统默认录音设备变了：{_source.Name} → {fresh.Name}");
                    _source = fresh;
                }
            }

            if (_source.IsLoopback)
            {
                try
                {
                    var opened = VoiceSource.OpenRender(_source.Name);
                    if (opened is null)
                    {
                        _lastError = $"找不到输出设备「{_source.Name}」，可能已拔掉或在声音设置里被禁用";
                        Log(_lastError);
                        Fail(_lastError);
                        return;
                    }

                    (loopDevice, loopOwner) = opened.Value;
                    loop = new WasapiLoopbackCapture(loopDevice);
                    converter = new Pcm16kConverter(loop.WaveFormat);

                    // WASAPI 的格式由系统混音决定（一般 48k 立体声 float32），
                    // 不能像 WaveIn 那样直接指定 16k 单声道，只能采完自己转。
                    Log($"回环格式 {loop.WaveFormat.SampleRate}Hz {loop.WaveFormat.Channels}ch {loop.WaveFormat.Encoding}");

                    loop.DataAvailable += OnLoopbackData;
                    loop.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception is not null) Log("回环录音异常: " + e.Exception.Message);
                    };
                }
                catch (Exception ex)
                {
                    _lastError = $"输出设备回环打不开（{_source.Name}）：{ex.Message}";
                    Log(_lastError);
                    try { loopOwner?.Dispose(); } catch { }
                    Fail(_lastError);
                    return;
                }
            }
            else
            {
                mic = new WaveInEvent
                {
                    DeviceNumber = _source.Index,
                    WaveFormat = new WaveFormat(16000, 16, 1),
                    BufferMilliseconds = 100,
                    NumberOfBuffers = 4
                };
                mic.DataAvailable += OnAudio;
                mic.RecordingStopped += (_, e) =>
                {
                    if (e.Exception is not null) Log("录音异常: " + e.Exception.Message);
                };
            }
        }

        lock (_audioLock)
        {
            _pcm.Clear();
            _collecting = true;
            _peak = 0;
            _samples = 0;
        }

        _remote = remote;
        Volatile.Write(ref _lastAudioAt, Environment.TickCount64);

        lock (_stateLock)
        {
            _mic = mic;
            _loopback = loop;
            _loopDevice = loopDevice;
            _loopOwner = loopOwner;
            _converter = converter;
            _active = true;
        }

        if (remote)
        {
            Log("开始接收手机音频（手机麦克风）");
            ShowOverlay();
            return;
        }

        try
        {
            if (loop is not null) loop.StartRecording();
            else mic!.StartRecording();
        }
        catch (Exception ex)
        {
            _lastError = _source.IsLoopback
                ? $"输出设备回环启动失败（{_source.Name}）：{ex.Message}"
                : $"麦克风打开失败（{_source.Name}）：{ex.Message}";
            Log(_lastError);
            StopInternal();
            Fail(_lastError);
            return;
        }

        Log($"开始采集 {_source.Label}");
        ShowOverlay();
    }

    /// <summary>
    /// 主控端上传的 PCM（16k / mono / s16le）。只有当前这句确实在等手机音频时才吃，
    /// 否则掉线的旧包会把新一轮识别污染掉。
    /// </summary>
    public void FeedRemote(byte[] pcm)
    {
        if (!_active || !_remote) return;
        Volatile.Write(ref _lastAudioAt, Environment.TickCount64);
        ProcessPcm(pcm, pcm.Length);
    }

    private void OnAudio(object? sender, WaveInEventArgs e) => ProcessPcm(e.Buffer, e.BytesRecorded);

    /// <summary>
    /// 回环来的原始音频是系统混音格式，先降到 16k 单声道再走同一条取值路径，
    /// 这样识别、剪静音、浮窗电平全部复用，不出现两套行为。
    /// </summary>
    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        var conv = _converter;
        if (conv is null) return;

        var pcm = conv.Convert(e.Buffer, e.BytesRecorded);
        if (pcm.Length > 0) ProcessPcm(pcm, pcm.Length);
    }

    /// <summary>
    /// 两种音源共用一条取值路径，保证行为完全一致。
    ///
    /// 这里只累积、不解码。用的是非流式模型（SenseVoice）：它要把整句话一次性看全
    /// 才能给出带标点的结果，边收边解是没有意义的。代价是松手后才出字，
    /// 换来的是准确率高一个档——用户抱怨的"效果很差"就是 14M 流式模型的锅。
    /// </summary>
    private void ProcessPcm(byte[] buffer, int bytes)
    {
        lock (_audioLock)
        {
            // _collecting 在 Stop 取完快照后立刻清零。
            // 录音设备/网络线程总有一两个在途的 buffer，不挡住它们会污染下一句。
            if (!_collecting) return;

            try
            {
                int count = bytes / 2;
                if (count == 0) return;

                var samples = new float[count];
                long sumSquares = 0;

                for (int i = 0; i < count; i++)
                {
                    short s = BitConverter.ToInt16(buffer, i * 2);
                    samples[i] = s / 32768f;
                    sumSquares += (long)s * s;

                    int abs = s < 0 ? -s : s;
                    if (abs > _peak) _peak = abs;
                }

                // 最多攒 30 秒。SenseVoice 对超长音频会开始掉准确率，
                // 而解码耗时是线性的（RTF≈0.1），30 秒要等 3 秒，再长就没法用了。
                const int maxSamples = 16000 * 30;
                if (_pcm.Count < maxSamples)
                {
                    _samples += count;
                    _pcm.AddRange(samples);
                }

                // 真实电平驱动音波浮窗，别用随机数糊弄
                double rms = Math.Sqrt(sumSquares / (double)count);
                _level = Math.Clamp((int)(rms / 8000.0 * 100), 0, 100);
                _overlay?.SetLevel(_level);

                // 录音时长要看得见——非流式没有中间文字，这是唯一的"还在录"反馈
                double secs = _samples / 16000.0;
                _overlay?.SetState("正在聆听…", $"{secs:F1} 秒");
            }
            catch (Exception ex)
            {
                Log("采集异常: " + ex.Message);
            }
        }
    }

    public void Stop()
    {
        WaveInEvent? mic;
        WasapiLoopbackCapture? loop;
        MMDevice? loopDevice;
        MMDeviceEnumerator? loopOwner;

        lock (_stateLock)
        {
            if (!_active) return;
            _active = false;
            mic = _mic;
            loop = _loopback;
            loopDevice = _loopDevice;
            loopOwner = _loopOwner;
            _mic = null;
            _loopback = null;
            _loopDevice = null;
            _loopOwner = null;
            _converter = null;
        }

        // 关键：StopRecording 必须在锁外调用。
        // WinMM 的 waveInReset 要等录音线程把所有缓冲区还回来，
        // 而录音线程的回调正在等 _audioLock —— 持锁调用就是死锁，
        // 现象是按了松手以后界面卡住、麦克风指示灯一直亮着。
        if (mic is not null)
        {
            try { mic.StopRecording(); } catch { }
            try { mic.Dispose(); } catch { }
        }

        // 回环同理：WASAPI 的采集线程也卡在 ProcessPcm 的 _audioLock 上。
        // 设备与枚举器必须等采集停了再放，否则音频客户端会拿到失效的 COM 接口。
        if (loop is not null)
        {
            try { loop.DataAvailable -= OnLoopbackData; } catch { }
            try { loop.StopRecording(); } catch { }
            try { loop.Dispose(); } catch { }
        }

        try { loopDevice?.Dispose(); } catch { }
        try { loopOwner?.Dispose(); } catch { }

        bool remote = _remote;
        string source = SourceName;

        float[] audio;
        int peak;
        long samples;

        lock (_audioLock)
        {
            // 取完快照立刻停止收集：录音线程/网络线程可能还有一两个在途 buffer
            _collecting = false;
            audio = _pcm.ToArray();
            _pcm.Clear();
            peak = _peak;
            samples = _samples;
        }

        _remote = false;

        double seconds = samples / 16000.0;

        // 解码放到独立线程，不用线程池：线程池的线程数受 CPU 核数限制，
        // 采集+编码正在吃满核的时候，Task.Run 可能要排几百毫秒才轮上，
        // 而这段时间正是用户盯着「正在识别…」的时候。
        int mySession = Interlocked.Increment(ref _session);

        _overlay?.SetState("正在识别…", $"{seconds:F1} 秒");

        var decodeThread = new System.Threading.Thread(
            () => FinishDecode(mySession, audio, peak, samples, seconds, remote, source))
        {
            IsBackground = true,
            Name = "minict-voice-decode",
            Priority = ThreadPriority.AboveNormal
        };
        decodeThread.Start();
    }

    /// <summary>
    /// 峰值低到"多半是驱动的音频增强把它压掉了"的程度。
    ///
    /// 只对**真麦克风**这么判：虚拟麦（UU远程 / ToDesk）本来就只有几百到两千，
    /// 那是干净的满电平数字信号，不是被压；回环抓到的是系统混音，手机音频走网络，
    /// 两者都不过这台机器的麦克风 DSP。
    ///
    /// 3000 这个门限来自实测：Realtek 开「音频增强」时最高 1083，关掉后最低 10314，
    /// 中间留着 10 倍余量，正常说话不会误报。
    /// </summary>
    private bool IsWeakLevel(int peak, bool remote)
    {
        if (remote || _source.IsLoopback || _source.Virtual) return false;
        return peak < 3000;
    }

    /// <summary>
    /// 剪掉首尾的纯静音，两头各留 150ms 余量。
    ///
    /// 用「整段峰值的一个比例」当门限，而不是固定值：手机麦克风增益差别很大，
    /// 固定门限在录音偏小的机器上会把整句话剪掉。整段都很轻（峰值本来就很低）时原样返回。
    /// </summary>
    private static float[] TrimSilence(float[] audio)
    {
        if (audio.Length < 16000) return audio;

        int peak = 0;
        foreach (var s in audio)
        {
            int v = (int)(Math.Abs(s) * 32768);
            if (v > peak) peak = v;
        }

        // 峰值不到 0.3%（≈100）就当作没说话，交给上层报「没有声音」
        if (peak < 100) return audio;

        int threshold = Math.Max(80, peak / 12);

        int first = 0, last = audio.Length - 1;
        while (first < last && Math.Abs(audio[first]) * 32768 < threshold) first++;
        while (last > first && Math.Abs(audio[last]) * 32768 < threshold) last--;

        const int pad = 16000 * 150 / 1000;
        first = Math.Max(0, first - pad);
        last = Math.Min(audio.Length - 1, last + pad);

        int len = last - first + 1;
        if (len >= audio.Length) return audio;

        var result = new float[len];
        Array.Copy(audio, first, result, 0, len);
        return result;
    }

    /// <summary>整段解码 + 结果分类。跑在线程池上，不占接收线程。</summary>
    private void FinishDecode(
        int mySession, float[] audio, int peak, long samples, double seconds, bool remote, string source)
    {
        if (_disposed) return;

        string text = "";

        if (audio.Length > 0)
        {
            OfflineRecognizer? rec;
            lock (_audioLock) rec = _recognizer;

            if (rec is not null)
            {
                // 掐掉首尾静音再解码。手机麦克风从按下到开口、说完到松手，
                // 两头各有一两百毫秒纯静音；SenseVoice 是按帧算的，
                // 少 0.5 秒就少 15% 的时间，识别结果一模一样。
                var trimmed = TrimSilence(audio);

                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var stream = rec.CreateStream();
                    stream.AcceptWaveform(16000, trimmed);
                    rec.Decode(stream);
                    text = (stream.Result.Text ?? "").Trim();
                    sw.Stop();
                    Log($"解码 {sw.ElapsedMilliseconds}ms / {seconds:F2}s 音频" +
                        (trimmed.Length < audio.Length
                            ? $"（掐静音后 {trimmed.Length / 16000.0:F2}s）"
                            : ""));
                }
                catch (Exception ex)
                {
                    Log("解码异常: " + ex.Message);
                }
            }
        }

        // 上一句迟到的结果不要覆盖这一句的状态
        if (mySession != Volatile.Read(ref _session)) return;

        Log($"停止识别 来源={source}  采样={seconds:F2}s  峰值={peak}  识别=「{text}」");

        _overlay?.SetState("完成", text);
        _overlay?.FadeOut();

        // 三种空结果的成因完全不同，分开报，否则用户只能一直"再试一次"
        if (text.Length == 0)
        {
            string message;

            if (samples == 0)
            {
                message = remote
                    ? "没收到手机音频，检查手机的麦克风权限"
                    : _source.IsLoopback
                        ? $"输出声卡「{_source.Name}」没有收到音频，确认它就是远程软件在用的那台设备"
                        : $"麦克风没有数据（{_source.Name}）";
            }
            else if (peak <= NoiseFloor)
            {
                // 虚拟设备、回环、真麦克风的"没有声音"是三种不同的病：
                // 前者要远程软件在推，中者要远程软件在放，后者要人真的站在麦克风前。
                // 笼统说一句"听不到人声"，用户只会去换设备，换哪个都不对。
                if (remote)
                    message = $"手机麦克风没有声音（峰值 {peak}），说话时靠近手机一点";
                else if (_source.IsLoopback)
                    message = $"输出声卡「{_source.Name}」没有声音：确认远程软件正把对端语音放到这台设备上。" +
                              "若它是用虚拟麦克风送声的，改选上面那组里的虚拟麦克风";
                else if (MicSelector.IsRemoteMic(_source.Name))
                    message = $"「{_source.Name}」没有声音（峰值 {peak}）：远程软件现在没有在推远端的声音。" +
                              "确认远端已经连上并且开了语音";
                else if (_source.Virtual)
                    message = $"「{_source.Name}」没有声音：这是虚拟声卡，需要远程软件（UU远程 / ToDesk）" +
                              "正把对端语音推进来。没连远程时它本来就是纯静音";
                else
                    message = $"麦克风几乎没收到声音（峰值 {peak}），检查是否被静音、被遮挡，或离得太远。" +
                              "若你不在电脑前、是靠远程软件说话，改选上面那组里带「远端人声」标记的设备";
            }
            else if (seconds < 0.35)
            {
                message = "说话时间太短";
            }
            else if (IsWeakLevel(peak, remote))
            {
                // 2026-12-04 实测的真实病根：Realtek 驱动的「音频增强」开着时，
                // 同一支麦克风、同一句话，峰值只有 300–1083，关掉后能到 10314–32768。
                // 它把人声当噪声压掉约 30 dB，识别自然只剩碎片。
                // 用户看到的只是"没听清"，然后反复重说——所以这里必须点破。
                message = $"电平偏低（峰值 {peak}）：去关掉麦克风的「音频增强」";
            }
            else
            {
                message = $"没有听清（峰值 {peak}），再试一次";
            }

            LastMessage = message;
            LastFailed = true;
            Failed?.Invoke(message);
            return;
        }

        LastMessage = text;
        LastFailed = false;
        Final?.Invoke(text);
    }

    private void StopInternal()
    {
        WaveInEvent? mic;
        WasapiLoopbackCapture? loop;
        MMDevice? loopDevice;
        MMDeviceEnumerator? loopOwner;

        lock (_stateLock)
        {
            _active = false;
            mic = _mic;
            loop = _loopback;
            loopDevice = _loopDevice;
            loopOwner = _loopOwner;
            _mic = null;
            _loopback = null;
            _loopDevice = null;
            _loopOwner = null;
            _converter = null;
        }

        if (mic is not null)
        {
            try { mic.DataAvailable -= OnAudio; } catch { }
            try { mic.StopRecording(); } catch { }
            try { mic.Dispose(); } catch { }
        }

        if (loop is not null)
        {
            try { loop.DataAvailable -= OnLoopbackData; } catch { }
            try { loop.StopRecording(); } catch { }
            try { loop.Dispose(); } catch { }
        }

        try { loopDevice?.Dispose(); } catch { }
        try { loopOwner?.Dispose(); } catch { }

        lock (_audioLock)
        {
            _collecting = false;
            _pcm.Clear();
        }

        _remote = false;
    }

    private void Fail(string message)
    {
        LastMessage = message;
        LastFailed = true;

        // 模型缺失之类的错误也要浮出来，否则用户按了没反应、手机只收到一行文字
        if (_overlay is null || _overlay.IsDisposed)
            ShowOverlay();

        _overlay?.SetState("语音不可用", message);
        _overlay?.FadeOut();
        Failed?.Invoke(message);
    }

    private void ShowOverlay()
    {
        var host = InputInjector.UiMarshalTarget;
        if (host is null || host.IsDisposed) return;

        try
        {
            host.BeginInvoke(new Action(() =>
            {
                if (_overlay is null || _overlay.IsDisposed)
                    _overlay = new VoiceOverlayForm();

                _overlay.ShowForRecognition(EngineName);
            }));
        }
        catch (Exception ex)
        {
            Log("浮窗显示失败: " + ex.Message);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _watchdog.Dispose(); } catch { }

        // 让在途的解码结果作废，别往已经关掉的窗口里粘字
        Interlocked.Increment(ref _session);

        StopInternal();

        OfflineRecognizer? rec;
        lock (_audioLock)
        {
            rec = _recognizer;
            _recognizer = null;
        }
        if (rec is not null)
        {
            try { rec.Dispose(); } catch { }
        }

        var overlay = _overlay;
        _overlay = null;
        if (overlay is not null && !overlay.IsDisposed)
        {
            try { overlay.BeginInvoke(new Action(() => overlay.Dispose())); } catch { }
        }
    }
}
