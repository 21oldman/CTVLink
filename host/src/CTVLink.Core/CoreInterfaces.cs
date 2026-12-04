using System.Buffers;

namespace CTVLink.Core;

public enum VideoCodec
{
    H264 = 1,
    Hevc = 2,
}

public enum CaptureResult
{
    Lost = -1,
    NoChange = 0,
    Ok = 1,
}

public enum EncoderStat
{
    CaptureUs = 0,
    ConvertUs = 1,
    EncodeUs = 2,
}

/// <summary>编码参数。与 CtvEncConfig 一一对应，但不含 struct_size（由互操作层填）。</summary>
public sealed class EncoderConfig
{
    public int AdapterIndex { get; set; } = -1;
    public uint OutputIndex { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;
    public VideoCodec Codec { get; set; } = VideoCodec.Hevc;
    public int BitrateKbps { get; set; } = 8000;
    /// <summary>0=速度优先 1=平衡 2=质量优先</summary>
    public int Quality { get; set; } = 1;
    /// <summary>0 → 默认 fps</summary>
    public int Gop { get; set; }
    /// <summary>0 → 自动</summary>
    public int Slices { get; set; }
    /// <summary>
    /// 画面适配模式：0=裁剪填满，1=完整适配（留黑边），2=平铺拉伸。
    /// </summary>
    public int ScaleMode { get; set; } = 1;
    /// <summary>空 = 自动探测；否则 pin 指定编码器名</summary>
    public string EncoderName { get; set; } = "";

    /// <summary>
    /// 采集后端：0=自动（WGC→DXGI→GDI）1=仅WGC 2=仅DXGI 3=仅GDI。
    /// 指定模式时不做静默降级，失败直接报错，便于定位问题。
    /// </summary>
    public int CaptureBackend { get; set; }

    /// <summary>
    /// 要投屏的窗口句柄；0 = 整个屏幕。
    /// 窗口投屏只有 WGC 支持，设置后会自动走 WGC。
    /// </summary>
    public long WindowHandle { get; set; }

    public EncoderConfig Clone() => (EncoderConfig)MemberwiseClone();

    public override string ToString() =>
        $"{Codec} {Width}x{Height}@{Fps} {BitrateKbps}kbps gop={Gop} enc={EncoderName}";
}

/// <summary>
/// 一个编码输出包。data 已从原生缓冲拷贝到池化数组 —— 原生指针只在下一次 read 前有效，
/// 拷一次（4K 关键帧约 300KB，<0.2ms）换掉整类悬垂指针崩溃，值得。
/// </summary>
public sealed class EncodedFrame : IDisposable
{
    private byte[]? _buffer;

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(EncodedFrame));
    public int Length { get; private init; }
    public long PtsMs { get; private init; }
    public bool IsKey { get; private init; }
    public int EncMs { get; private init; }

    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);

    internal static EncodedFrame Rent(int size, long ptsMs, bool isKey, int encMs)
    {
        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
        return new EncodedFrame { _buffer = buf, Length = size, PtsMs = ptsMs, IsKey = isKey, EncMs = encMs };
    }

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b is not null) ArrayPool<byte>.Shared.Return(b);
    }
}

/// <summary>一块 PCM（s16le 交织）。同样来自池化数组。</summary>
public sealed class AudioFrame : IDisposable
{
    private byte[]? _buffer;

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(AudioFrame));
    public int Length { get; private init; }
    public uint SampleOffset { get; private init; }
    public long TsMs { get; private init; }

    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);

    internal static AudioFrame Rent(int size, uint sampleOffset, long tsMs)
    {
        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(size, 1));
        return new AudioFrame { _buffer = buf, Length = size, SampleOffset = sampleOffset, TsMs = tsMs };
    }

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b is not null) ArrayPool<byte>.Shared.Return(b);
    }
}

public interface IEncoderApi : IDisposable
{
    string Name { get; }
    int SourceWidth { get; }
    int SourceHeight { get; }

    CaptureResult Capture(int timeoutMs);
    bool Encode();
    EncodedFrame? Read();
    bool Reconfigure(EncoderConfig cfg);
    void ForceKeyframe();
    bool ResetCapture(out int width, out int height);
    long Stat(EncoderStat which);
}

public interface IAudioApi : IDisposable
{
    AudioFrame? Read(int timeoutMs);
    bool Restart();
    int LatencyMs { get; }
}

/// <summary>数据报出口。生产环境是 UDP socket，测试环境可注入丢包/抖动。</summary>
public interface IDatagramSink
{
    void Send(ReadOnlySpan<byte> datagram);
}

public interface IVideoPacketizer
{
    /// <summary>把一个 Annex-B 帧切成若干 UDP 数据报并发出，返回发出片数。</summary>
    int Packetize(ReadOnlySpan<byte> annexB, uint frameId, bool isKey, uint tsMs, IDatagramSink sink);
}

public interface IControlChannel : IAsyncDisposable
{
    event Action<Protocol.ControlMessage>? Received;
    bool IsConnected { get; }
    ValueTask SendAsync(Protocol.ControlMessage message, CancellationToken ct = default);
    ValueTask<Protocol.ControlMessage?> RequestAsync(Protocol.ControlMessage message, TimeSpan timeout, CancellationToken ct = default);
    Task ConnectAsync(string host, int port, CancellationToken ct = default);
}

public sealed record DiscoveredDevice(
    string TvId,
    string Name,
    string Model,
    string Address,
    int TcpPort,
    int MaxWidth,
    int MaxHeight,
    string[] Codecs,
    bool NeedPair,
    DateTimeOffset LastSeen);

public interface IDeviceDiscovery : IAsyncDisposable
{
    IReadOnlyList<DiscoveredDevice> Snapshot();
    Task ProbeAsync(CancellationToken ct = default);
    Task StartAsync(CancellationToken ct = default);
}

/// <summary>统计采样，供码率决策使用。</summary>
public sealed record StatsSample(
    double LostRate,
    int RttMs,
    int DecQueue,
    double RecvFps,
    double DecMs,
    /* 发送端实际编码帧率。
     *
     * 静态画面会被采集循环 skip 掉（画面没变化就不编），此时 RecvFps 天然低于目标帧率。
     * 原先用 RecvFps 对比目标帧率判断"带宽喂不动"，会把这种情况误判成拥塞，
     * 一路把码率从 20000 砍到 4700 —— 画面糊了，但帧率一点没变好。
     * 有 SentFps 才能区分"没发"和"发了但没到"。 */
    double SentFps = 0);

public interface IBitratePolicy
{
    EncoderConfig Next(StatsSample sample, EncoderConfig current);
}
