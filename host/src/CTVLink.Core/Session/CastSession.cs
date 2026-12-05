using System.Net;
using System.Security.Cryptography;
using System.Text;
using CTVLink.Core.Adaptive;
using CTVLink.Core.Control;
using CTVLink.Core.Media;
using CTVLink.Protocol;

namespace CTVLink.Core.Session;

public enum SessionState
{
    Idle,
    DeviceSelected,
    Pairing,
    Starting,
    Streaming,
    Reconfiguring,
    Stopping,
}

/// <summary>开流参数（来自设置页）。宽高为 0 表示自动，按电视能力与编码器能力取交集。</summary>
public sealed record CastOptions
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Fps { get; init; } = 60;
    public int BitrateKbps { get; init; }
    /// <summary>编码质量：0=速度优先 1=平衡 2=质量优先</summary>
    public int Quality { get; init; } = 2;

    /// <summary>采集后端：0=自动 1=WGC 2=DXGI 3=GDI</summary>
    public int CaptureBackend { get; init; }
    /// <summary>窗口句柄；0=整屏</summary>
    public long WindowHandle { get; init; }
    public string EncoderName { get; init; } = "";
    public VideoCodec? PreferredCodec { get; init; }
    public bool AudioEnabled { get; init; } = true;
    /// <summary>用户可调音画偏移（-200~+200），正=视频比音频晚出。v1 只记录并随 stream_start 下发。</summary>
    public int AudioOffsetMs { get; init; }
    /// <summary>音频垫静音时长；v1 固定 66，后续由 av_drift 反馈调整。</summary>
    // 24ms：越小延迟越低，但太小会在电视音频缓冲不足时产生断续。
    // 原先 66ms 过于保守，是整条链路延迟的主要贡献之一。
    public int AudioPadMs { get; init; } = 24;
    /// <summary>
    /// 画面适配模式：0=裁剪填满，1=完整适配（留黑边），2=平铺拉伸。
    /// </summary>
    public int ScaleMode { get; init; } = 1;
}

/// <summary>给 UI 的实时状态快照。</summary>
public sealed record SessionStats(
    int Width,
    int Height,
    int Fps,
    int BitrateKbps,
    double RecvFps,
    double LostRate,
    int RttMs,
    int DecQueue,
    double DecMs,
    int AvDriftMs,
    double EncodeMs,
    bool AudioEnabled);

public sealed class CastException : Exception
{
    public CastException(string message, string code = "internal") : base(message) => Code = code;
    public string Code { get; }
}

/// <summary>
/// 一次投屏会话的完整编排：配对 → 能力裁剪 → 开流 → 三线程推送 → 自适应 → 重连。
///
/// 能跑起来的关键是三条流水线互不阻塞：
///   - 视频：Capture→Encode→Read→Packetize→UDP（本线程做完全部工作）
///   - 音频：采集线程只负责收包入队，独立的 pacer 线程按 t0+k*5ms 的绝对时刻表发送
///   - 控制：TCP 读循环在 Control 层，这里只处理回调
/// 任何一条被拖慢都不能影响另外两条，否则要么画面冻结、要么声音断续。
/// </summary>
public sealed class CastSession : IAsyncDisposable
{
    private const int AudioQueueCapacity = 32;          // 32 × 5ms = 160ms
    private const int AudioPacketMs = ProtocolConstants.AUDIO_PACKET_MS;
    private const int AudioSamplesPerPacket = ProtocolConstants.AUDIO_SAMPLES_PER_PACKET;

    /// <summary>用户音画偏移折算进 pad_ms：正值让音频多等，抵消电视音频 DSP 滞后。</summary>
    private int EffectivePadMs => Math.Clamp(_opts.AudioPadMs + _opts.AudioOffsetMs, 0, 500);

    private readonly object _lifecycle = new();
    private readonly BitratePolicy _policy = new();
    private readonly object _audioLock = new();
    private readonly Queue<AudioChunk> _audioQueue = new();
    private int _timerPeriodSet;
    private readonly string _hostId;
    private readonly string _hostName;

    private CancellationTokenSource? _ct;
    private volatile bool _stopping;
    private volatile bool _mediaRun;
    private volatile bool _forceKey;

    /* 场景切换检测用的包大小滑动平均。
     *
     * QSV/NVENC 这些硬件编码器不做场景分析（h264_qsv 没有 sc_threshold 参数），
     * 镜头一切换，新场景的第一帧只能当普通 P 帧硬编 —— 它参考的是完全不同的画面，
     * 编码器拿现有码率编不动，出来就是一片块。
     *
     * 但编码器「编不动」这件事有客观表征：这一包的体积会显著大于平时。
     * 用滑动平均做基线，超阈值就认为发生了场景切换，下一帧强制 IDR。
     * 代价是多一个关键帧（约 2~3 帧的码率），换来的是切换瞬间不再糊。 */
    private double _pktSizeAvg;
    private long _sceneSwitches;
    private long _lastSceneSwitchMs;
    private int _reconnecting;

    private TcpControlChannel? _ctl;
    private IEncoderApi? _enc;
    private IAudioApi? _audio;
    private UdpMediaSink? _sink;
    private NackCache? _nack;
    private VideoPacketizer? _pkt;
    private FecEncoder? _fec;
    private CachingSink? _cacheSink;

    private Thread? _videoThread;
    private Thread? _audioCapThread;
    private Thread? _audioPaceThread;
    private Thread? _statsThread;

    private DiscoveredDevice? _device;
    private CastOptions _opts = new();
    private DeviceCaps? _caps;
    private EncoderConfig? _cfg;

    /* 用户设定的帧率上限。
     *
     * 自适应的「帧率优先恢复」会在网络干净时把 30fps 拉回 60fps，
     * 但用户显式设 30fps 往往就是因为电视端扛不住 60 ——
     * 实测升回 60 后 decQ 冲到 6、recv 掉到 54，画面开始抖。
     * 策略可以降，但不能越过用户设的值。 */
    private int _userFpsCap;
    private string _token = "";
    private int _sessionId;
    private string _pktError = "";
    private bool _pktErrorReported;
    private long _throttleSkips;
    /* 上次统计时刻的 iter/skip，用来算"实际编码帧率"（见 StatsSample.SentFps） */
    private long _lastIterForFps;
    private long _lastSkipForFps;
    private long _lastFpsAtMs;
    private long _iterations;             /* 采集循环迭代计数（看门狗用） */
    private long _watchIter;              /* 看门狗：上次观察到的迭代数 */
    private long _watchIterAt;            /* 该数值最后变化的时刻 */
    private long _capToSendMs;        /* 最近一帧「采集→发送」耗时 */
    private long _capToSendMaxMs;     /* 峰值 */
    private long _nextDueMs;          /* 下一帧应送编码的时刻（绝对节拍，避免累积偏差） */
    private long _lastSendMs;         /* 上一帧真正送进编码器的时刻，用于限制最小间隔 */
    private string _lastPolicyReason = "";   /* 最近一次自适应决策原因，拼进 diag 便于诊断 */
    private int  _frameIntervalMs = 33;
    private uint _audioSeq;
    private uint _audioOffset;
    private long _lastStatsAt;
    private long _lastLostHandlingMs;
    private long _lastStalePenaltyMs;

    private StatsSample? _latestSample;
    private StatsMessage? _latestStatsMsg;
    private SessionStats? _lastUiStats;

    public CastSession(string? hostId = null, string? hostName = null)
    {
        _hostName = string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName!;
        _hostId = string.IsNullOrWhiteSpace(hostId)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName)))[..16].ToLowerInvariant()
            : hostId!;
    }

    public SessionState State { get; private set; } = SessionState.Idle;

    public DiscoveredDevice? Device => _device;

    public EncoderConfig? ActiveConfig => _cfg;

    public DeviceCaps? Caps => _caps;

    public SessionStats? LastStats => _lastUiStats;

    /// <summary>配对成功后电视下发的会话令牌，UI 负责持久化，下次走 hello 免配对。</summary>
    public string SessionToken => _token;

    public string? LastError { get; private set; }

    /// <summary>视频流水线最近状态，用于 UI/自检排查"有连接但没画面"。</summary>
    public string PipelineDiag => _diag;
    private volatile string _diag = "";

    public event Action<SessionState>? StateChanged;
    public event Action<SessionStats>? StatsUpdated;
    public event Action<string>? ErrorOccurred;

    // =====================================================================
    // 对外 API
    // =====================================================================

    /// <summary>
    /// 启动投屏。若 <paramref name="token"/> 为空且设备需要配对，
    /// 会通过 <paramref name="pinPrompt"/> 询问 6 位配对码。
    /// 该方法会阻塞到真正开流（或抛异常），调用方应放在后台线程。
    /// </summary>
    public async Task StartAsync(
        DiscoveredDevice device,
        string? nonce,
        string? token,
        CastOptions options,
        Func<CancellationToken, Task<string?>>? pinPrompt = null,
        CancellationToken ct = default)
    {
        lock (_lifecycle)
        {
            if (State != SessionState.Idle)
                throw new InvalidOperationException($"会话当前状态 {State}，不能重复启动");
            _stopping = false;
            _ct = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        _device = device;
        _opts = options;
        _token = token ?? "";
        LastError = null;
        _lastUiStats = null;
        _latestStatsMsg = null;
        _latestSample = null;
        _lastStatsAt = Environment.TickCount64;

        try
        {
            SetState(SessionState.DeviceSelected);
            await ConnectControlAsync().ConfigureAwait(false);

            SetState(SessionState.Pairing);
            _caps = await HandshakeAsync(device, nonce ?? "", pinPrompt).ConfigureAwait(false);

            var cfg = Negotiate(_caps, _opts);
            _cfg = CreateEncoder(cfg);

            SetState(SessionState.Starting);
            await StartStreamAsync().ConfigureAwait(false);
            SetState(SessionState.Streaming);
        }
        catch (Exception ex)
        {
            LastError = ex is CastException ce ? DescribePairError(ce) : ex.Message;
            RaiseError(LastError);
            await StopInternalAsync("error").ConfigureAwait(false);
            throw;
        }
    }

    public Task StopAsync(string reason = "user") => StopInternalAsync(reason);

    private static string DescribePairError(CastException e) => e.Code switch
    {
        "pin" => "配对码错误，请核对电视上显示的 6 位数字",
        "locked" => "配对失败次数过多，电视已锁定，请稍后再试",
        "busy" => "电视正在被另一台电脑投屏",
        "ver" => "协议版本不兼容，请升级电视端",
        "caps" => "电视不支持任何可用的编码组合",
        _ => e.Message,
    };

    // =====================================================================
    // 连接 / 配对
    // =====================================================================

    private async Task ConnectControlAsync()
    {
        var dev = _device ?? throw new InvalidOperationException("未选择设备");
        var ctl = new TcpControlChannel();
        ctl.Received += OnControlMessage;
        ctl.Disconnected += OnControlDisconnected;

        await ctl.ConnectAsync(dev.Address, dev.TcpPort, _ct!.Token).ConfigureAwait(false);
        _ctl = ctl;

        // 订阅后立刻补一次能力（有些固件只在 welcome 里给）
        if (_caps is null) _caps = CapsFromDevice(dev);
    }

    private async Task<DeviceCaps> HandshakeAsync(DiscoveredDevice dev, string nonce,
        Func<CancellationToken, Task<string?>>? pinPrompt)
    {
        if (!string.IsNullOrEmpty(_token))
        {
            var welcome = await RequestAsync(new HelloMessage
            {
                HostId = _hostId,
                HostName = _hostName,
                SessionToken = _token,
            }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            if (welcome is WelcomeMessage w)
                return w.Caps ?? CapsFromDevice(dev);
            // token 失效 → 退回配对流程
        }

        string? pin = pinPrompt is null ? null : await pinPrompt(_ct!.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pin))
            throw new CastException("已取消配对", "pin");
        pin = pin.Trim();

        var resp = await RequestAsync(new PairReqMessage
        {
            HostId = _hostId,
            HostName = _hostName,
            Nonce = nonce,
            PinSha256 = PinHash(pin, nonce),
        }, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        switch (resp)
        {
            case PairOkMessage ok:
                _token = ok.SessionToken;
                return ok.Caps ?? CapsFromDevice(dev);
            case PairErrMessage err:
                throw new CastException(err.Code, err.Code);
            case BusyMessage busy:
                throw new CastException($"被 {busy.OwnerName} 占用", "busy");
            default:
                throw new CastException("配对超时，电视无响应", "internal");
        }
    }

    /// <summary>
    /// 配对码哈希。客户端实现（Kotlin ControlServer.verifyPin）是
    /// <c>sha256Hex(pin + ":" + nonce)</c>，nonce 用 announce 里的字符串原文，
    /// 这里必须逐字节一致，否则配对永远失败。
    /// </summary>
    public static string PinHash(string pin, string nonce)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(pin + ":" + (nonce ?? "")));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private async Task<ControlMessage?> RequestAsync(ControlMessage msg, TimeSpan timeout)
    {
        var ctl = _ctl ?? throw new InvalidOperationException("控制通道未连接");
        return await ctl.RequestAsync(msg, timeout, _ct!.Token).ConfigureAwait(false);
    }

    private static DeviceCaps CapsFromDevice(DiscoveredDevice dev)
    {
        var codecs = new List<string>();
        foreach (var c in dev.Codecs)
        {
            var s = c.ToLowerInvariant();
            codecs.Add(s switch
            {
                "h264" or "avc" or "avc1" => "avc",
                "h265" or "hevc" or "hvc1" or "hev1" => "hevc",
                _ => s,
            });
        }
        if (codecs.Count == 0) codecs.Add("avc");
        return new DeviceCaps
        {
            Codecs = codecs.Distinct().ToArray(),
            MaxW = dev.MaxWidth,
            MaxH = dev.MaxHeight,
            MaxFps = 60,
            AudioPcm = true,
        };
    }

    // =====================================================================
    // 能力裁剪与编码器创建
    // =====================================================================

    private EncoderConfig Negotiate(DeviceCaps caps, CastOptions opts)
    {
        var encoders = NativeEncoder.Enumerate();
        bool hasHevc = encoders.Any(e => e.Codec == VideoCodec.Hevc);
        bool hasH264 = encoders.Any(e => e.Codec == VideoCodec.H264);

        VideoCodec codec;
        if (opts.PreferredCodec is { } pref && encoders.Any(e => e.Codec == pref))
            codec = pref;
        /* 默认优先 H.264。
         *
         * 理论 HEVC 码率效率更高，但实测 QSV 上 H.264 画质明显更好：
         * 同一动画、1080p60 / 20000kbps，H.264 sharp 1629 vs HEVC 779~1052，
         * 且 HEVC 下 decQ 长期在 5~6（电视解码压力更大）。
         * 电视不支持 avc 时才退 HEVC。
         * 用户可在编码器下拉框里显式指定，或通过 PreferredCodec 覆盖。 */
        else if (hasH264 && caps.Supports("avc"))
            codec = VideoCodec.H264;
        else if (caps.Supports("hevc") && hasHevc)
            codec = VideoCodec.Hevc;
        else if (hasHevc)
            codec = VideoCodec.Hevc;
        else
            throw new CastException("本机没有可用的编码器（NVENC/QSV/AMF/libx265）", "caps");

        if (!caps.Supports("hevc") && codec == VideoCodec.Hevc && caps.Supports("avc") && hasH264)
            codec = VideoCodec.H264;

        var sameCodec = encoders.Where(e => e.Codec == codec).ToList();
        int encMaxW = sameCodec.Count > 0 ? sameCodec.Max(e => e.MaxW) : 1920;
        int encMaxH = sameCodec.Count > 0 ? sameCodec.Max(e => e.MaxH) : 1080;
        if (encMaxW <= 0) encMaxW = 3840;
        if (encMaxH <= 0) encMaxH = 2160;

        int capW = caps.MaxW > 0 ? caps.MaxW : 1920;
        int capH = caps.MaxH > 0 ? caps.MaxH : 1080;

        int maxW = Math.Min(Math.Min(capW, encMaxW), 3840);
        int maxH = Math.Min(Math.Min(capH, encMaxH), 2160);

        int w, h;
        if (opts.Width > 0 && opts.Height > 0)
        {
            w = Math.Min(opts.Width, maxW);
            h = Math.Min(opts.Height, maxH);
        }
        else
        {
            // 自动：优先 4K，保持 16:9，且不超出两边上限
            w = maxW;
            h = (int)(w * 9L / 16L);
            if (h > maxH) { h = maxH; w = (int)(h * 16L / 9L); }
        }

        // 常见编码器的对齐要求（NVENC 要求 2 的倍数，部分要求 16）
        w &= ~1;
        h &= ~1;
        if (w < 320) w = 320;
        if (h < 180) h = 180;

        int fps = Math.Clamp(opts.Fps <= 0 ? 30 : opts.Fps, 10, caps.MaxFps > 0 ? Math.Min(caps.MaxFps, 120) : 60);
        _userFpsCap = fps;

        int bitrate = opts.BitrateKbps > 0 ? opts.BitrateKbps : DefaultBitrate(w, h, fps);

        return new EncoderConfig
        {
            Width = w,
            Height = h,
            Fps = fps,
            Codec = codec,
            BitrateKbps = bitrate,
            /* 0.5 秒一个 IDR。
             *
             * 原来 1 秒（gop=fps）。投屏画面里运动幅度极不均匀，
             * 2 秒才刷一次关键帧时，P 帧误差会一路累积，
             * 表现就是快速运动（视频里的镜头摇移、游戏转视角）时出现马赛克和拖影。
             * 缩短到 0.5 秒，代价是多几个 I 帧（约占码率 5%），换来的是运动画面干净得多。 */
            Gop = Math.Max(1, fps / 2),
            /* Quality 默认 2 → QSV 用 preset=medium 而不是 faster。
             * faster 在大面积渐变/文字场景下明显发糊，20000kbps 也救不回来 ——
             * preset 影响的是「同样码率下画质」，不是码率本身。 */
            Quality = opts.Quality,
            ScaleMode = opts.ScaleMode,
            EncoderName = opts.EncoderName ?? "",
            CaptureBackend = opts.CaptureBackend,
            WindowHandle = opts.WindowHandle,
        };
    }

    private static int DefaultBitrate(int w, int h, int fps)
    {
        long px = (long)w * h;
        double factor = px switch
        {
            > 7_000_000 => 1.0,   // 4K
            > 3_000_000 => 0.5,   // 1440p
            _ => 0.25,            // 1080p
        };
        int baseKbps = (int)(18000 * factor * (fps >= 60 ? 1.4 : 1.0));
        return Math.Clamp(baseKbps, 2000, 45000);
    }

    /// <summary>
    /// 按「目标编码格式 → 硬件 → 软件」的顺序逐个尝试创建编码器，失败就往下走。
    /// 不能只依赖「自动」：某些机器上 NVENC/QSV 探测得到但打不开（驱动未加载、
    /// 无权限、被独占），必须能退回 libx265/libx264，否则整个投屏直接起不来。
    /// 返回实际生效的配置（编码格式/分辨率可能被降级）。
    /// </summary>
    private EncoderConfig CreateEncoder(EncoderConfig cfg)
    {
        bool tvHevc = _caps is null || _caps.Supports("hevc");
        bool tvAvc = _caps is null || _caps.Supports("avc") || _caps.Supports("h264");

        var available = new List<(string Name, VideoCodec Codec, bool IsHw, int MaxW, int MaxH)>();
        try { available.AddRange(NativeEncoder.Enumerate()); } catch { }

        var ordered = available
            .Where(e => (e.Codec == VideoCodec.Hevc && tvHevc) || (e.Codec == VideoCodec.H264 && tvAvc))
            .OrderBy(e => string.Equals(e.Name, cfg.EncoderName, StringComparison.OrdinalIgnoreCase) ? -1 : 0)
            .ThenBy(e => e.Codec == cfg.Codec ? 0 : 1)
            .ThenBy(e => e.IsHw ? 0 : 1)
            .ToList();

        if (ordered.Count == 0) ordered = available.ToList();

        var attempts = new List<EncoderConfig>();

        foreach (var e in ordered)
        {
            var a = FitToEncoder(cfg, e.MaxW, e.MaxH);
            a.Codec = e.Codec;
            a.EncoderName = e.Name;
            attempts.Add(a);
        }

        // 硬件全挂时给软件编码器一个低分辨率兜底（libx265 4K60 在纯 CPU 上可能跟不上）
        foreach (var e in ordered.Where(x => !x.IsHw))
        {
            var a = FitToEncoder(cfg, e.MaxW, e.MaxH);
            a.Codec = e.Codec;
            a.EncoderName = e.Name;
            a.Width = Math.Min(a.Width, 1920);
            a.Height = Math.Min(a.Height, 1080) & ~1;
            a.Fps = Math.Min(a.Fps, 30);
            a.BitrateKbps = Math.Min(a.BitrateKbps, 8000);
            if (!attempts.Any(x => x.EncoderName == a.EncoderName && x.Width == a.Width && x.Fps == a.Fps))
                attempts.Add(a);
        }

        // 最后一档：交给原生层自动探测
        var auto = cfg.Clone();
        auto.EncoderName = "";
        attempts.Add(auto);

        string lastErr = "未知错误";
        foreach (var a in attempts)
        {
            var enc = NativeEncoder.TryCreate(a, out var err);
            if (enc is not null)
            {
                _enc = enc;
                return a;
            }
            lastErr = err;
        }

        throw new CastException($"创建编码器失败：{lastErr}", "internal");
    }

    private static EncoderConfig FitToEncoder(EncoderConfig cfg, int maxW, int maxH)
    {
        var a = cfg.Clone();
        if (maxW <= 0) maxW = a.Width;
        if (maxH <= 0) maxH = a.Height;

        double scale = Math.Min(1.0, Math.Min((double)maxW / a.Width, (double)maxH / a.Height));
        a.Width = Math.Max(320, (int)(a.Width * scale) & ~1);
        a.Height = Math.Max(180, (int)(a.Height * scale) & ~1);
        return a;
    }

    // =====================================================================
    // 开流
    // =====================================================================

    private async Task StartStreamAsync()
    {
        var dev = _device!;
        var cfg = _cfg!;

        if (_opts.AudioEnabled && _audio is null)
        {
            _audio = NativeAudio.TryCreate(AudioPacketMs, out var audioErr);
            if (_audio is null)
            {
                RaiseError($"音频不可用（{audioErr}），本次投屏为纯视频");
                _opts = _opts with { AudioEnabled = false };
            }
        }

        _sessionId = Random.Shared.Next(1, int.MaxValue);
        _audioSeq = 0;
        _audioOffset = 0;
        lock (_audioLock) ClearAudioQueue();

        var start = new StreamStartMessage
        {
            SessionId = (uint)_sessionId,
            Width = cfg.Width,
            Height = cfg.Height,
            Fps = cfg.Fps,
            Codec = cfg.Codec == VideoCodec.Hevc ? "hevc" : "h264",
            BitrateKbps = cfg.BitrateKbps,
            Gop = cfg.Gop > 0 ? cfg.Gop : cfg.Fps,
            UdpPort = ProtocolConstants.PORT_MEDIA,
            Audio = _opts.AudioEnabled ? new AudioParams
            {
                Codec = "pcm",
                Rate = ProtocolConstants.AUDIO_RATE,
                Ch = ProtocolConstants.AUDIO_CH,
                Bits = ProtocolConstants.AUDIO_BITS,
                PacketMs = AudioPacketMs,
                PadMs = EffectivePadMs,
            } : null,
        };

        var resp = await RequestAsync(start, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        int udpPort = ProtocolConstants.PORT_MEDIA;
        switch (resp)
        {
            case StreamReadyMessage ready:
                if (ready.UdpPort > 0) udpPort = ready.UdpPort;
                break;
            case BusyMessage busy:
                throw new CastException($"被 {busy.OwnerName} 占用", "busy");
            case StreamStopMessage stop:
                throw new CastException($"电视拒绝开流：{stop.Reason}", "internal");
            default:
                throw new CastException("等待 stream_ready 超时", "internal");
        }

        var target = new IPEndPoint(IPAddress.Parse(dev.Address), udpPort);
        _sink = new UdpMediaSink(target);
        _nack = new NackCache();
        /* FEC 块大小 8（开销 12.5%）。
         *
         * 曾为了「修复块内连丢两个」调到 4（开销 25%），
         * 但后来发现当时依据的"损坏帧"是 screenrecord 的假象 ——
         * 小米电视上 screenrecord 捕获 MediaCodec Surface 会有色度平面错位，
         * 录出来的视频本身就是坏的；同一时刻用 screencap 截屏完全正常。
         * 既然不是丢包导致，没必要多花 25% 带宽。回到 8。
         */
        _fec = new FecEncoder { Enabled = true, BlockSize = ProtocolConstants.FEC_BLOCK_SIZE };
        _pkt = new VideoPacketizer((uint)_sessionId, cfg.Codec, _fec);
        _cacheSink = new CachingSink(_nack, _sink);

        _lastStatsAt = Environment.TickCount64;
        _latestStatsMsg = null;
        _latestSample = null;
        _mediaRun = true;
        RaiseTimerResolution();

        _videoThread = StartThread("ctv-video", ThreadPriority.AboveNormal, VideoLoop);
        if (_opts.AudioEnabled)
        {
            _audioCapThread = StartThread("ctv-audio-cap", ThreadPriority.Highest, AudioCaptureLoop);
            _audioPaceThread = StartThread("ctv-audio-pace", ThreadPriority.Highest, AudioPaceLoop);
        }
        _statsThread = StartThread("ctv-stats", ThreadPriority.BelowNormal, StatsLoop);
    }

    private static Thread StartThread(string name, ThreadPriority priority, Action body)
    {
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception) { /* 线程异常由循环内的 stop 标志收口 */ }
        })
        {
            IsBackground = true,
            Name = name,
            Priority = priority,
        };
        t.Start();
        return t;
    }

    // =====================================================================
    // 视频流水线
    // =====================================================================

    private void VideoLoop()
    {
        var enc = _enc;
        var pkt = _pkt;
        var sink = _cacheSink;
        if (enc is null || pkt is null || sink is null)
        {
            _diag = $"video-loop-abort enc={enc is not null} pkt={pkt is not null} sink={sink is not null}";
            return;
        }

        _frameIntervalMs = Math.Max(1, 1000 / Math.Max(1, _cfg?.Fps ?? 30));
        _nextDueMs = 0;
        _diag = $"video-loop-enter enc={enc.Name} interval={_frameIntervalMs}ms";
        uint frameId = 0;
        int idleIters = 0;
        bool warned = false;
        int capOk = 0, encTrue = 0, framesOut = 0;
        CaptureResult lastCapture = CaptureResult.NoChange;
        while (_mediaRun && !_stopping)
        {
            Interlocked.Increment(ref _iterations);
            bool mustKey = false;
            if (_forceKey)
            {
                _forceKey = false;
                try { enc.ForceKeyframe(); } catch (ObjectDisposedException) { break; }
                mustKey = true;
            }

            /* Capture 的等待超时必须**明显大于**一帧的间隔。
             *
             * 原来固定写 16ms，而 60fps 的帧间隔是 16.67ms ——
             * 采集端下一帧到得比超时早一丁点就成，晚一丁点就判"无变化"。
             * 实测由此产生 48% 的空转（iter=1088 里 skip=528），
             * 表现为帧率在 43~60 之间来回抖、画面跟着糊一下清一下。
             *
             * 按当前帧间隔的 1.5 倍取超时：有帧时 wait_for 立即返回，
             * 这个值只在真正没帧时才起作用，放宽没有代价。
             */
            int capWait = Math.Clamp((1000 / Math.Max(1, _cfg?.Fps ?? 60)) * 3 / 2, 16, 60);
            CaptureResult r;
            try { r = enc.Capture(capWait); }
            catch (ObjectDisposedException) { break; }
            lastCapture = r;
            if (r == CaptureResult.Ok) capOk++;

            if (r == CaptureResult.Lost)
            {
                HandleCaptureLost();
                // 连续约 1 秒采集失效：锁屏 / 安全桌面 / 采集器崩了
                if (++idleIters >= 60 && !warned)
                {
                    warned = true;
                    RaiseError("屏幕采集失效（ACCESS_LOST），可能处于锁屏或安全桌面，恢复后会继续");
                }
                continue;
            }
            if (r != CaptureResult.Ok)
            {
                // NoChange 是正常现象（静态桌面经变帧判重后不产生新帧），不能当错误
                idleIters = 0;
                continue;
            }
            idleIters = 0;

            /* 按目标帧率节流。
             *
             * 采集端（DXGI）实测能跑 50fps 以上，而编码配置是 30fps。
             * 不节流的话，50 多帧会全部塞进声明为 30fps 的编码器：
             * 时间戳按 30fps 递增、帧数却翻倍，播放端时间轴错乱，
             * 表现的正是「明显延迟和卡顿」。 */
            /* 用绝对节拍而不是「距离上次 >= 间隔」：
             * TickCount64 的实际分辨率约 15.6ms，逐次比较会累积偏差
             * （实测 30fps 配出 38fps）。这里按起点+帧序号算出应发时刻，
             * 偏差不会累积。 */
            /* 间隔必须跟着**当前**编码配置走。
             * 自适应会把 fps 从 60 降到 30（带宽/延迟触发），若节流仍按初始 60 算，
             * 编码器就会被喂 60fps 却声明 30fps —— 时间轴再次错乱。 */
            int curInterval = Math.Max(1, 1000 / Math.Max(1, _cfg?.Fps ?? 30));
            if (curInterval != _frameIntervalMs)
            {
                _frameIntervalMs = curInterval;
                _nextDueMs = 0;   /* 配置变了，重新对齐节拍 */
            }

            long nowMs = Environment.TickCount64;
            if (_nextDueMs == 0) _nextDueMs = nowMs;
            if (nowMs < _nextDueMs && !mustKey)
            {
                Interlocked.Increment(ref _throttleSkips);
                Thread.Sleep(1);
                continue;
            }
            /* 最小间隔保护。
             *
             * 绝对节拍的好处是不累积误差，但某一帧处理超时（实测 cap2send 峰值 62ms）
             * 之后 _nextDueMs 会落后于当前时刻；此时只做「严重滞后才重置」是不够的 ——
             * 落后 5ms 这种「轻微滞后」会让下一帧立刻发出去，实际间隔变成 5ms。
             * 观感上就是：卡一下 → 突然快放两帧 → 再卡，也就是用户说的"拉扯"。
             *
             * 这里强制相邻两帧至少隔半个帧周期，宁可丢一点节拍精度，也不让间隔忽长忽短。
             */
            if (!mustKey && _lastSendMs > 0 && nowMs - _lastSendMs < _frameIntervalMs / 2)
            {
                Interlocked.Increment(ref _throttleSkips);
                Thread.Sleep(1);
                continue;
            }

            // 关键帧不参与节流：电视那边正因为缺片黑屏，早一帧发出去就早一帧恢复。
            _nextDueMs = mustKey ? nowMs + _frameIntervalMs : _nextDueMs + _frameIntervalMs;
            if (_nextDueMs < nowMs) _nextDueMs = nowMs + _frameIntervalMs;  /* 严重滞后则重新对齐 */
            _lastSendMs = nowMs;

            bool ok;
            try { ok = enc.Encode(); }
            catch (ObjectDisposedException) { break; }
            if (ok) encTrue++;
            if (!ok)
            {
                if (++idleIters >= 60 && !warned)
                {
                    warned = true;
                    RaiseError("编码器持续返回失败（Encode=false），可能硬件编码器不可用");
                }
                continue;
            }

            while (_mediaRun)
            {
                EncodedFrame? frame;
                try { frame = enc.Read(); }
                catch (ObjectDisposedException) { return; }
                if (frame is null) break;

                using (frame)
                {
                    framesOut++;

                    /* 场景切换检测：非关键帧的包体积突然远超基线 → 下一帧强制 IDR。
                     *
                     * 阈值定在 4 倍、且两次触发至少间隔 2 秒。
                     * 一开始用 2.5 倍，实测快速运动（视频里的镜头摇移、窗口拖动）
                     * 也会被误判，10 秒内插了 4 个 IDR —— I 帧体积是 P 帧的十几倍，
                     * 结果码率飙高、电视解码跟不上（decQ 冲到 8），自适应反而降档到 30fps。
                     * 宁可漏判也不能误判：漏判的代价是切换瞬间糊一下，
                     * 误判的代价是持续降档。 */
                    if (!frame.IsKey && frame.Data.Length > 0)
                    {
                        if (_pktSizeAvg <= 0)
                            _pktSizeAvg = frame.Data.Length;
                        else
                        {
                            long sinceLast = NowMs() - _lastSceneSwitchMs;
                            if (frame.Data.Length > _pktSizeAvg * 4.0
                                && _pktSizeAvg > 512
                                && sinceLast > 2000)
                            {
                                _forceKey = true;
                                _sceneSwitches++;
                                _lastSceneSwitchMs = NowMs();
                            }
                            _pktSizeAvg = _pktSizeAvg * 0.95 + frame.Data.Length * 0.05;
                        }
                    }

                    try
                    {
                        uint ts = (uint)(frame.PtsMs > 0 ? frame.PtsMs : NowMs());
                        pkt.Packetize(frame.Data, frameId++, frame.IsKey, ts, sink);

                        /* 诊断：采集→发送 的耗时。用来区分延迟发生在 Host 内部
                         * （采集队列/编码）还是电视端（重组/调度/解码）。 */
                        long lagNow = NowMs() - ts;
                        _capToSendMs = lagNow;
                        if (lagNow > _capToSendMaxMs) _capToSendMaxMs = lagNow;
                    }
                    catch (Exception ex)
                    {
                        // 以前这里是空 catch：如果分包本身抛异常，会表现为
                        // "编码明明出包了但电视一个包都收不到"，且毫无线索。
                        _pktError = $"{ex.GetType().Name}: {ex.Message}";
                        if (!_pktErrorReported)
                        {
                            _pktErrorReported = true;
                            RaiseError($"分包失败：{_pktError}");
                        }
                    }
                }
            }

            if ((Interlocked.Read(ref _iterations) & 63) == 0)
                _diag = $"enc={enc.Name} iter={_iterations} capOk={capOk} encTrue={encTrue} out={framesOut} lastCap={lastCapture} pktErr={(_pktError.Length == 0 ? "none" : _pktError)} sent={_sink?.DatagramsSent} sendErr={_sink?.SendErrors} cap2send={_capToSendMs}ms(max={_capToSendMaxMs}) intv={_frameIntervalMs} skip={_throttleSkips} scene={_sceneSwitches} policy=[{_lastPolicyReason}]";
        }
    }

    private void HandleCaptureLost()
    {
        long now = Environment.TickCount64;
        if (now - _lastLostHandlingMs < 500) return;
        _lastLostHandlingMs = now;

        var enc = _enc;
        var cfg = _cfg;
        if (enc is null || cfg is null) return;

        try
        {
            if (!enc.ResetCapture(out int w, out int h) || w <= 0 || h <= 0) return;

            // 分辨率变了：按新源尺寸与电视能力重新裁剪目标分辨率
            var next = cfg.Clone();
            var caps = _caps;
            int maxW = Math.Min(w, caps is { MaxW: > 0 } ? caps.MaxW : w);
            int maxH = Math.Min(h, caps is { MaxH: > 0 } ? caps.MaxH : h);
            int targetW = Math.Min(next.Width, maxW);
            int targetH = (int)(targetW * 9L / 16L);
            if (targetH > maxH) { targetH = maxH; targetW = (int)(targetH * 16L / 9L); }
            next.Width = Math.Max(320, targetW & ~1);
            next.Height = Math.Max(180, targetH & ~1);

            if (next.Width == cfg.Width && next.Height == cfg.Height) return;
            if (!enc.Reconfigure(next)) return;

            _cfg = next;
            SetState(SessionState.Reconfiguring);
            PostReconfig(next);
            SetState(SessionState.Streaming);
            _forceKey = true;
        }
        catch (Exception) { }
    }

    private void PostReconfig(EncoderConfig cfg)
    {
        Post(new StreamReconfigMessage
        {
            Width = cfg.Width,
            Height = cfg.Height,
            Fps = cfg.Fps,
            Codec = cfg.Codec == VideoCodec.Hevc ? "hevc" : "h264",
            BitrateKbps = cfg.BitrateKbps,
            Gop = cfg.Gop > 0 ? cfg.Gop : cfg.Fps,
            UdpPort = ProtocolConstants.PORT_MEDIA,
            Audio = _opts.AudioEnabled ? new AudioParams
            {
                Codec = "pcm",
                Rate = ProtocolConstants.AUDIO_RATE,
                Ch = ProtocolConstants.AUDIO_CH,
                Bits = ProtocolConstants.AUDIO_BITS,
                PacketMs = AudioPacketMs,
                PadMs = EffectivePadMs,
            } : null,
        });
    }

    // =====================================================================
    // 音频流水线（采集 + 绝对时刻表发送）
    // =====================================================================

    /// <summary>
    /// 采集线程：把原生返回的任意长度 PCM 切成 960 字节（5ms）小块再入队。
    ///
    /// 必须切开：WASAPI 一次可能给 10ms，若整块按 5ms 节拍发，sample_offset 会 +480，
    /// 电视端按「上包 + 240」判丢包，会被误判成连续丢包并触发 PLC 补静音。
    /// </summary>
    private void AudioCaptureLoop()
    {
        var audio = _audio;
        if (audio is null) return;
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        const int chunk = ProtocolConstants.AUDIO_PAYLOAD;

        while (_mediaRun && !_stopping)
        {
            AudioFrame? frame;
            try { frame = audio.Read(AudioPacketMs); }
            catch (ObjectDisposedException) { break; }
            if (frame is null) continue;

            using (frame)
            {
                int total = frame.Length;
                int offset = 0;
                int i = 0;
                while (offset < total)
                {
                    int len = Math.Min(chunk, total - offset);
                    var buf = pool.Rent(chunk);
                    frame.Data.Slice(offset, len).CopyTo(buf);
                    if (len < chunk) buf.AsSpan(len, chunk - len).Clear();

                    var item = new AudioChunk
                    {
                        Buffer = buf,
                        Length = len,
                        Offset = frame.SampleOffset + (uint)(i * AudioSamplesPerPacket),
                        Ts = frame.TsMs > 0 ? frame.TsMs + i * AudioPacketMs : NowMs(),
                    };

                    AudioChunk? dropped = null;
                    lock (_audioLock)
                    {
                        if (_audioQueue.Count >= AudioQueueCapacity)
                            dropped = _audioQueue.Dequeue();
                        _audioQueue.Enqueue(item);
                    }
                    if (dropped is not null) pool.Return(dropped.Buffer);

                    offset += len;
                    i++;
                }
            }
        }
    }

    private void AudioPaceLoop()
    {
        using var timer = new NativeTimer();
        var sink = _sink;
        if (sink is null) return;

        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var buf = new byte[MediaHeader.Size + ProtocolConstants.AUDIO_PAYLOAD];
        var payload = buf.AsSpan(MediaHeader.Size, ProtocolConstants.AUDIO_PAYLOAD);

        long start = Environment.TickCount64;
        long next = start;
        int k = 0;

        while (_mediaRun && !_stopping)
        {
            timer.WaitUntil(next);

            long now = Environment.TickCount64;
            // 只有落后超过 12ms（2 个节拍以上）才重对齐；
            // 阈值太小会把 1~8ms 的系统唤醒抖动误判成"掉队"，结果是节拍被拖慢到 8ms。
            if (now - next > 12)
            {
                start = now;
                k = 0;
                next = now;
            }

            AudioChunk? item = null;
            lock (_audioLock)
            {
                if (_audioQueue.Count > 0) item = _audioQueue.Dequeue();
            }

            int len;
            uint offset;
            long ts;

            if (item is null)
            {
                // 队列空 → 发 5ms 静音占位，保持时间轴连续
                payload.Clear();
                len = ProtocolConstants.AUDIO_PAYLOAD;
                offset = _audioOffset;
                ts = NowMs();
            }
            else
            {
                len = item.Length;
                item.Buffer.AsSpan(0, len).CopyTo(payload);
                if (len < ProtocolConstants.AUDIO_PAYLOAD) payload[len..].Clear();
                offset = item.Offset;
                ts = item.Ts;
                pool.Return(item.Buffer);
            }

            try
            {
                var h = MediaHeader.CreateAudio((uint)_sessionId, _audioSeq++, offset, (uint)ts);
                h.WriteTo(buf);
                sink.Send(buf.AsSpan(0, MediaHeader.Size + len));
            }
            catch (ObjectDisposedException) { break; }

            _audioOffset = offset + AudioSamplesPerPacket;
            k++;
            next = start + k * AudioPacketMs;
        }
    }

    private void ClearAudioQueue()
    {
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        while (_audioQueue.Count > 0) pool.Return(_audioQueue.Dequeue().Buffer);
    }

    private sealed class AudioChunk
    {
        public required byte[] Buffer { get; init; }
        public int Length { get; init; }
        public uint Offset { get; init; }
        public long Ts { get; init; }
    }

    // =====================================================================
    // 统计 / 自适应
    // =====================================================================

    private void StatsLoop()
    {
        while (_mediaRun && !_stopping)
        {
            Thread.Sleep(ProtocolConstants.STATS_INTERVAL_MS);
            if (!_mediaRun || _stopping) break;

            long now = Environment.TickCount64;
            var msg = _latestStatsMsg;
            var cfg = _cfg;

            if (msg is not null)
            {
                /* 实际编码帧率 = (iter - skip) 的增量 / 时间。
                 * iter 是采集循环次数，skip 是被"画面没变化"跳过的次数，
                 * 差值才是真正编出去、发出去的帧。 */
                long iterSnap = Interlocked.Read(ref _iterations);
                long skipSnap = Interlocked.Read(ref _throttleSkips);
                double sentFps = 0;
                if (_lastFpsAtMs > 0)
                {
                    double secs = (now - _lastFpsAtMs) / 1000.0;
                    if (secs > 0.5)
                        sentFps = Math.Max(0, ((iterSnap - _lastIterForFps) - (skipSnap - _lastSkipForFps)) / secs);
                }
                _lastIterForFps = iterSnap;
                _lastSkipForFps = skipSnap;
                _lastFpsAtMs = now;

                _latestSample = new StatsSample(
                    msg.Video?.LostRate ?? 0,
                    msg.RttMs > 0 ? msg.RttMs : _ctl?.LastRttMs ?? 0,
                    msg.Video?.DecQueue ?? 0,
                    msg.Video?.RecvFps ?? 0,
                    msg.Video?.DecMs ?? 0,
                    sentFps);
                _lastStatsAt = now;
            }
            else if (now - _lastStatsAt > 3000)
            {
                // 3 个周期没有 stats → 按协议降一档码率
                if (now - _lastStalePenaltyMs > 3000)
                {
                    _lastStalePenaltyMs = now;
                    _latestSample = new StatsSample(0.04, _ctl?.LastRttMs ?? 0, 0, 0, 0);
                }
                _lastStatsAt = now;
            }

            /* 采集看门狗。
             *
             * DXGI 的 Capture 偶发会卡死不返回（原生阻塞调用，C# 侧无法中断），
             * 表现为推流循环整体停转：控制连接还活着、stats 照常上报，
             * 但一个媒体包都不再产生 —— 电视那边就是「画面忽然没了」，
             * 用户感受是「投屏不一会就断开了」。
             *
             * 这里监控发送计数，超过 5 秒没有新增就判定采集卡死并重建采集器。
             */
            /* 用「采集循环迭代数」做基准，而不是发送包数：
             * 桌面完全静止时 Capture 返回 NoChange，本来就不编码、不发送，
             * 用发送量判断会把正常的静态场景误判成卡死。 */
            long iterNow = Interlocked.Read(ref _iterations);
            if (iterNow == _watchIter)
            {
                if (_watchIterAt != 0 && now - _watchIterAt > 5000)
                {
                    _watchIterAt = now;   /* 先更新时间，避免连续重建 */
                    var encForReset = _enc;
                    RaiseError("采集疑似卡死（5 秒无采集轮转），正在重建采集器");
                    _ = Task.Run(() =>
                    {
                        try { encForReset?.ResetCapture(out _, out _); }
                        catch (Exception) { }
                    });
                }
            }
            else
            {
                _watchIter = iterNow;
                _watchIterAt = now;
            }

            if (cfg is not null && _latestSample is { } sample)
            {
                try { ApplyPolicy(sample, cfg); }
                catch (Exception) { }
            }

            RaiseStats(msg);
        }
    }

    private void ApplyPolicy(StatsSample sample, EncoderConfig current)
    {
        var next = _policy.Next(sample, current);
        if (!_policy.LastDecisionChanged) return;
        _lastPolicyReason = _policy.LastReason;

        // 策略只能往下压，不能超过用户设定的帧率
        if (_userFpsCap > 0 && next.Fps > _userFpsCap)
        {
            next.Fps = _userFpsCap;
            _lastPolicyReason += $" (capped {_userFpsCap})";
        }
        if (next.Codec != current.Codec) return;

        // 自适应链是通用表，不能超过电视宣布的能力上限
        if (_caps is { } caps)
        {
            int maxW = caps.MaxW > 0 ? caps.MaxW : next.Width;
            int maxH = caps.MaxH > 0 ? caps.MaxH : next.Height;
            if (next.Width > maxW || next.Height > maxH)
            {
                double scale = Math.Min((double)maxW / next.Width, (double)maxH / next.Height);
                next.Width = Math.Max(320, (int)(next.Width * scale) & ~1);
                next.Height = Math.Max(180, (int)(next.Height * scale) & ~1);
            }
        }
        if (next.Width == current.Width && next.Height == current.Height
            && next.Fps == current.Fps && next.BitrateKbps == current.BitrateKbps)
            return;

        var enc = _enc;
        if (enc is null) return;
        if (!enc.Reconfigure(next)) return;

        _cfg = next;

        /* 只有分辨率或编码格式变化才需要通知电视重建解码器 + 强制 IDR。
         *
         * 帧率/码率变化时 enc.Reconfigure 已经生效，电视端不需要做任何事：
         * MediaCodec 的解码能力与帧率无关，RenderScheduler 按 pts 调度也不依赖 fps。
         *
         * 原先无条件下发 StreamReconfig 并置 _forceKey，导致自适应每次把 60 降到 30
         * 都触发一次解码器重建（黑屏 0.2~0.5 秒）+ 一个多余的 IDR。 */
        bool sizeChanged = next.Width != current.Width
                        || next.Height != current.Height
                        || next.Codec != current.Codec;
        if (sizeChanged)
        {
            PostReconfig(next);
            _forceKey = true; // 新分辨率下立刻给一个 IDR，避免电视用旧参数集解新流
        }
    }

    private void RaiseStats(StatsMessage? msg)
    {
        var cfg = _cfg;
        if (cfg is null) return;

        double encodeMs = 0;
        try { encodeMs = _enc?.Stat(EncoderStat.EncodeUs) / 1000.0 ?? 0; } catch { }

        var stats = new SessionStats(
            cfg.Width, cfg.Height, cfg.Fps, cfg.BitrateKbps,
            msg?.Video?.RecvFps ?? 0,
            msg?.Video?.LostRate ?? 0,
            msg?.RttMs > 0 ? msg.RttMs : _ctl?.LastRttMs ?? 0,
            msg?.Video?.DecQueue ?? 0,
            msg?.Video?.DecMs ?? 0,
            msg?.AvDriftMs ?? 0,
            encodeMs,
            _opts.AudioEnabled);

        _lastUiStats = stats;
        try { StatsUpdated?.Invoke(stats); } catch { }
    }

    // =====================================================================
    // 控制消息处理
    // =====================================================================

    private void OnControlMessage(ControlMessage msg)
    {
        switch (msg)
        {
            case StatsMessage stats:
                _latestStatsMsg = stats;
                break;

            case KeyframeReqMessage:
                _forceKey = true;
                Post(new KeyframeAckMessage());
                break;

            case NackMessage nack:
                HandleNack(nack);
                break;

            case StreamStopMessage stop:
                LastError = $"电视停止了投屏（{stop.Reason}）";
                _ = Task.Run(() => StopInternalAsync("tv"));
                break;

            case AudioModeReqMessage mode:
                RaiseError($"电视请求切换音频模式为 {mode.Mode}（v1 仅支持 PCM，已忽略）");
                break;
        }
    }

    private void HandleNack(NackMessage nack)
    {
        var nackCache = _nack;
        var sink = _sink;
        if (nackCache is null || sink is null) return;

        /* 同步发送，不再走 Task.Run。
         *
         * 重传是延迟最敏感的路径：电视端 200ms 补齐窗口里，NACK 往返占掉一半。
         * 原来每次 NACK 都 Task.Run 丢进线程池，编码线程和 UI 线程忙的时候
         * 排队几毫秒到几十毫秒不等 —— 这点延迟正好卡在补齐窗口边缘，
         * 表现为"偶尔还是有马赛克"。
         *
         * 一轮 NACK 最多 64 个分片（约 83KB），同步发出去不到 1ms，
         * 控制通道本来也不是延迟敏感路径，直接发更划算。 */
        foreach (var idx in nack.FragIdxs)
        {
            if (idx is < 0 or > ushort.MaxValue) continue;
            if (nackCache.TryGet(nack.FrameId, (ushort)idx, out var datagram))
            {
                try { sink.Send(datagram.Span); } catch (ObjectDisposedException) { return; }
            }
        }
    }

    private void OnControlDisconnected()
    {
        if (_stopping || State == SessionState.Idle) return;
        if (Interlocked.Exchange(ref _reconnecting, 1) != 0) return;
        _ = Task.Run(ReconnectAsync);
    }

    private void Post(ControlMessage msg)
    {
        var ctl = _ctl;
        var ct = _ct;
        if (ctl is null || ct is null) return;
        _ = Task.Run(async () =>
        {
            try { await ctl.SendAsync(msg, ct.Token).ConfigureAwait(false); }
            catch { }
        });
    }

    // =====================================================================
    // 断线重连（指数退避 1/2/4/8s，最多 6 次）
    // =====================================================================

    private async Task ReconnectAsync()
    {
        var dev = _device;
        var ct = _ct;
        if (dev is null || ct is null) { Interlocked.Exchange(ref _reconnecting, 0); return; }

        PauseMedia();
        await DisposeControlAsync().ConfigureAwait(false);
        SetState(SessionState.Reconfiguring);

        try
        {
            for (int attempt = 1; attempt <= 6 && !_stopping; attempt++)
            {
                int delaySec = attempt switch { 1 => 1, 2 => 2, 3 => 4, _ => 8 };
                try { await Task.Delay(TimeSpan.FromSeconds(delaySec), ct.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (_stopping) return;

                try
                {
                    await ConnectControlAsync().ConfigureAwait(false);
                    var caps = await HandshakeAsync(dev, "", null).ConfigureAwait(false);
                    _caps = caps;
                    var cfg = _cfg ?? Negotiate(caps, _opts);
                    if (_enc is null) cfg = CreateEncoder(cfg);
                    _cfg = cfg;

                    SetState(SessionState.Starting);
                    await StartStreamAsync().ConfigureAwait(false);
                    SetState(SessionState.Streaming);
                    RaiseError("连接已恢复");
                    return;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    await DisposeControlAsync().ConfigureAwait(false);
                }
            }

            LastError = "与控制端断开，重连 6 次均失败";
            RaiseError(LastError);
            await StopInternalAsync("reconnect-failed").ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _reconnecting, 0);
        }
    }

    // =====================================================================
    // 停止与清理
    // =====================================================================

    private async Task StopInternalAsync(string reason)
    {
        lock (_lifecycle)
        {
            if (_stopping && State == SessionState.Idle) return;
            _stopping = true;
        }

        SetState(SessionState.Stopping);
        try { _ct?.Cancel(); } catch { }

        try
        {
            if (_ctl is { IsConnected: true })
                await _ctl.SendAsync(new StreamStopMessage { Reason = reason },
                    new CancellationTokenSource(500).Token).ConfigureAwait(false);
        }
        catch { }

        PauseMedia();
        await DisposeControlAsync().ConfigureAwait(false);

        try { _enc?.Dispose(); } catch { }
        try { _audio?.Dispose(); } catch { }
        _enc = null;
        _audio = null;
        _cfg = null;
        _caps = null;

        lock (_lifecycle)
        {
            _ct?.Dispose();
            _ct = null;
        }
        _mediaRun = false;
        SetState(SessionState.Idle);
        _stopping = false;
    }

    private void PauseMedia()
    {
        _mediaRun = false;

        JoinQuietly(_videoThread);
        JoinQuietly(_audioCapThread);
        JoinQuietly(_audioPaceThread);
        JoinQuietly(_statsThread);
        _videoThread = null;
        _audioCapThread = null;
        _audioPaceThread = null;
        _statsThread = null;

        var nack = _nack;
        var sink = _sink;
        _nack = null;
        _sink = null;
        _pkt = null;
        _fec = null;
        _cacheSink = null;

        try { nack?.Dispose(); } catch { }
        try { sink?.Dispose(); } catch { }

        lock (_audioLock) ClearAudioQueue();
        RestoreTimerResolution();
    }

    private static void JoinQuietly(Thread? t)
    {
        if (t is null || !t.IsAlive) return;
        try { t.Join(800); } catch { }
    }

    private async Task DisposeControlAsync()
    {
        var ctl = _ctl;
        _ctl = null;
        if (ctl is null) return;
        try { await ctl.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private void SetState(SessionState state)
    {
        if (State == state) return;
        State = state;
        try { StateChanged?.Invoke(state); } catch { }
    }

    private void RaiseError(string message)
    {
        LastError = message;
        try { ErrorOccurred?.Invoke(message); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint ms);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint ms);

    /// <summary>
    /// 把系统定时器精度提到 1ms。NativeTimer 的高精度模式在部分机器上会退化为
    /// 普通可等待定时器（唤醒粒度约 8~15.6ms），音频节拍会被拖慢，必须兜底。
    /// </summary>
    private void RaiseTimerResolution()
    {
        if (Interlocked.Exchange(ref _timerPeriodSet, 1) != 0) return;
        try { TimeBeginPeriod(1); } catch { }
    }

    private void RestoreTimerResolution()
    {
        if (Interlocked.Exchange(ref _timerPeriodSet, 0) != 1) return;
        try { TimeEndPeriod(1); } catch { }
    }

    private static long NowMs()
    {
        long t;
        try { t = NativeInfo.ClockNowMs(); }
        catch { t = -1; }
        return t > 0 ? t : Environment.TickCount64;
    }

    /// <summary>发送侧装饰器：先进 NACK 缓存再发 UDP，重传时能从缓存取回原包。</summary>
    private sealed class CachingSink : IDatagramSink
    {
        private readonly NackCache _cache;
        private readonly IDatagramSink _inner;

        public CachingSink(NackCache cache, IDatagramSink inner)
        {
            _cache = cache;
            _inner = inner;
        }

        public void Send(ReadOnlySpan<byte> datagram)
        {
            _cache.Add(datagram);
            _inner.Send(datagram);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopInternalAsync("dispose").ConfigureAwait(false); } catch { }
        GC.SuppressFinalize(this);
    }
}
