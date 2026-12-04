using System.Buffers.Binary;

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CTVLink.Core.Media;
using CTVLink.Protocol;

namespace CTVLink.Loopback;

/// <summary>
/// 假电视：在单机上模拟完整 Client 行为，用来端到端验证 Host 的
/// 发现 → 配对 → 开流 → 收流 → 重组链路。
///
/// 监听 47822 应答 probe，47820 提供控制服务，47821 收 UDP 媒体。
/// 音视频分别落盘 tvmock_video.h265 / tvmock_audio.pcm，可直接用 ffprobe 验证。
/// </summary>
internal static class Tvmock
{
    private const string TvId = "0011223344556677";
    private const string TvName = "tvmock 电视";
    private const string TvModel = "CTVLink Mock 1080p";
    private const string MockToken = "6d6f636b2d746f6b656e2d3030303030303030303030303030";

    private static readonly object ConsoleLock = new();
    private static readonly object SendLock = new();

    private static string _outDir = Environment.CurrentDirectory;
    private static volatile bool _stop;
    private static int _seconds = -1;
    private static bool _exitAfterSession;

    private static Socket? _discovery;
    private static TcpListener? _control;
    private static NetworkStream? _ctlStream;
    private static string _nonce = NewHex(8);
    private static bool _paired;

    // 媒体接收状态（一个会话一份）
    private static FrameReassembler? _reassembler;
    private static Socket? _media;
    private static Thread? _mediaThread;
    private static Thread? _statsThread;
    private static FileStream? _videoFile;
    private static FileStream? _audioFile;
    private static bool _mediaRun;
    private static uint _sessionId;
    private static long _videoFrames;
    private static long _keyFrames;
    private static long _videoBytes;
    private static long _audioPackets;
    private static long _audioBytes;
    private static long _audioLost;
    private static long _sessionStartMs;
    private static int _statsTicks;
    private static uint _lastAudioOffset;
    private static bool _audioOffsetInit;

    private static Thread? _acceptThread;
    private static Thread? _discoveryThread;

    public static int Run(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--out" when i + 1 < args.Length:
                    _outDir = Path.GetFullPath(args[++i]);
                    break;
                case "--seconds" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], out var s)) _seconds = s;
                    break;
                case "--once":
                    _exitAfterSession = true;
                    break;
                default:
                    Console.Error.WriteLine($"未知参数: {args[i]}");
                    return 2;
            }
        }

        Directory.CreateDirectory(_outDir);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _stop = true;
        };

        Log("tvmock —— CTVLink 假电视");
        Log($"  输出目录 : {_outDir}");
        Log($"  tv_id    : {TvId}   name: {TvName}");
        Log($"  监听     : 47822(发现) 47820(控制) 47821(媒体)");

        try
        {
            StartDiscovery();
            StartControl();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"启动失败：{ex.Message}");
            return 3;
        }

        _sessionStartMs = Environment.TickCount64;
        long deadline = _seconds > 0 ? Environment.TickCount64 + _seconds * 1000L : long.MaxValue;

        Log("等待 Host 探测…（Ctrl+C 结束）");
        while (!_stop && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(200);
            if (_exitAfterSession && !_mediaRun && _videoFrames > 0) break;
        }

        _stop = true;
        StopSession("shutdown", printSummary: false);
        try { _control?.Stop(); } catch { }
        try { _discovery?.Close(); } catch { }
        PrintTotals();
        return 0;
    }

    // ==================================================================
    // 发现
    // ==================================================================

    private static void StartDiscovery()
    {
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
        sock.Bind(new IPEndPoint(IPAddress.Any, ProtocolConstants.PORT_DISCOVERY));
        try
        {
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                new MulticastOption(IPAddress.Parse(ProtocolConstants.MULTICAST), IPAddress.Any));
        }
        catch (SocketException) { }

        _discovery = sock;
        _discoveryThread = new Thread(() => DiscoveryLoop(sock))
        {
            IsBackground = true,
            Name = "tv-discovery",
        };
        _discoveryThread.Start();
    }

    private static void DiscoveryLoop(Socket sock)
    {
        var buf = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop)
        {
            int n;
            try
            {
                n = sock.ReceiveFrom(buf, ref remote);
            }
            catch (Exception)
            {
                if (_stop) break;
                continue;
            }
            if (n <= 0) continue;

            string text;
            try { text = Encoding.UTF8.GetString(buf, 0, n); }
            catch { continue; }

            try
            {
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("t", out var t)
                    || !string.Equals(t.GetString(), "probe", StringComparison.Ordinal))
                    continue;
            }
            catch (JsonException) { continue; }

            _nonce = NewHex(8);
            var announce = JsonSerializer.SerializeToUtf8Bytes(new
            {
                t = "announce",
                ver = ProtocolConstants.VERSION,
                tv_id = TvId,
                name = TvName,
                model = TvModel,
                w = 1920,
                h = 1080,
                codecs = new[] { "hevc", "avc" },
                need_pair = !_paired,
                nonce = _nonce,
                tcp_port = ProtocolConstants.PORT_CONTROL,
            });

            try
            {
                var ep = (IPEndPoint)remote;
                sock.SendTo(announce, ep);
                Log($"probe ← {ep}  → announce need_pair={!_paired}");
            }
            catch (SocketException) { }
        }
    }

    // ==================================================================
    // 控制
    // ==================================================================

    private static void StartControl()
    {
        _control = new TcpListener(IPAddress.Any, ProtocolConstants.PORT_CONTROL);
        _control.Start();
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "tv-control" };
        _acceptThread.Start();
    }

    private static void AcceptLoop()
    {
        while (!_stop)
        {
            TcpClient client;
            try
            {
                client = _control!.AcceptTcpClient();
            }
            catch (Exception)
            {
                if (_stop) break;
                continue;
            }

            client.NoDelay = true;
            Log($"控制连接 ← {client.Client.RemoteEndPoint}");
            try
            {
                ServeClient(client);
            }
            catch (Exception ex)
            {
                Log($"控制会话异常：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                StopSession("client-closed", printSummary: true);
                try { client.Close(); } catch { }
            }
        }
    }

    private static void ServeClient(TcpClient client)
    {
        using var stream = client.GetStream();
        _ctlStream = stream;
        var lenBuf = new byte[4];

        while (!_stop && client.Connected)
        {
            if (!ReadExact(stream, lenBuf)) break;
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
            if (len == 0 || len > ProtocolConstants.CONTROL_MAX_JSON) break;

            var json = new byte[len];
            if (!ReadExact(stream, json)) break;

            var msg = ControlCodec.DecodeJson(json);
            if (msg is null) continue;
            HandleControl(msg);
        }

        _ctlStream = null;
    }

    private static void HandleControl(ControlMessage msg)
    {
        switch (msg)
        {
            case PairReqMessage pair:
            {
                // 假电视不校验 pin，但把收到的哈希打出来，便于确认 Host 走了配对分支
                Log($"pair_req  nonce={pair.Nonce}  pin_sha256={Short(pair.PinSha256)}  → pair_ok");
                _paired = true;
                Send(new PairOkMessage
                {
                    SessionToken = MockToken,
                    TvId = TvId,
                    TvName = TvName,
                    Caps = Caps(),
                });
                break;
            }

            case HelloMessage:
                Log("hello → welcome");
                Send(new WelcomeMessage
                {
                    SessionId = (uint)Random.Shared.Next(1, int.MaxValue),
                    Caps = Caps(),
                });
                break;

            case StreamStartMessage start:
                StartSession(start);
                break;

            case StreamReconfigMessage reconfig:
                Log($"stream_reconfig {reconfig.Width}x{reconfig.Height}@{reconfig.Fps} {reconfig.BitrateKbps}kbps");
                break;

            case StreamStopMessage stop:
                Log($"stream_stop reason={stop.Reason}");
                StopSession("host-stop", printSummary: true);
                break;

            case PingMessage ping:
                Send(new PongMessage { T0 = ping.T0, T1 = Environment.TickCount64 });
                break;

            case NackMessage nack:
                Log($"nack frame={nack.FrameId} frags={nack.FragIdxs.Length}");
                break;

            case KeyframeAckMessage:
                Log("keyframe_ack ← Host（已强制 IDR）");
                break;
        }
    }

    private static DeviceCaps Caps() => new()
    {
        Codecs = ["hevc", "avc"],
        MaxW = 1920,
        MaxH = 1080,
        MaxFps = 60,
        AudioPcm = true,
        AudioAac = false,
    };

    private static void StartSession(StreamStartMessage start)
    {
        StopSession("restart", printSummary: true);

        _sessionId = start.SessionId;
        _reassembler = new FrameReassembler(frameTimeoutMs: 500, maxPendingFrames: 32,
            fecBlockSize: ProtocolConstants.FEC_BLOCK_SIZE);
        _videoFile = new FileStream(Path.Combine(_outDir, "tvmock_video.h265"),
            FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        _audioFile = new FileStream(Path.Combine(_outDir, "tvmock_audio.pcm"),
            FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);

        _videoFrames = _keyFrames = _videoBytes = _audioPackets = _audioBytes = _audioLost = 0;
        _audioOffsetInit = false;
        _lastAudioOffset = 0;
        _statsTicks = 0;

        int port = start.UdpPort > 0 ? start.UdpPort : ProtocolConstants.PORT_MEDIA;
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { sock.ReceiveBufferSize = 8 * 1024 * 1024; } catch (SocketException) { }
        sock.Bind(new IPEndPoint(IPAddress.Any, port));
        _media = sock;
        _mediaRun = true;

        Log($"stream_start {start.Width}x{start.Height}@{start.Fps} {start.Codec} " +
            $"{start.BitrateKbps}kbps a={start.Audio?.Codec ?? "off"} session={start.SessionId} udp={port}");

        Send(new StreamReadyMessage
        {
            UdpPort = port,
            RecvBufBytes = 8 * 1024 * 1024,
            AudioReady = start.Audio is not null,
        });

        _mediaThread = new Thread(() => MediaLoop(sock)) { IsBackground = true, Name = "tv-media" };
        _mediaThread.Start();
        _statsThread = new Thread(StatsLoop) { IsBackground = true, Name = "tv-stats" };
        _statsThread.Start();
    }

    private static void MediaLoop(Socket sock)
    {
        var buf = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (_mediaRun && !_stop)
        {
            int n;
            try { n = sock.ReceiveFrom(buf, ref remote); }
            catch (Exception)
            {
                if (!_mediaRun || _stop) break;
                if (sock.SocketType == SocketType.Dgram) continue;
                break;
            }
            if (n <= 0) continue;

            var span = buf.AsSpan(0, n);
            if (!MediaHeader.TryParse(span, out var h)) continue;
            if (h.SessionId != _sessionId) continue;

            var payload = span[MediaHeader.Size..];

            if (h.Type == ProtocolConstants.TYPE_AUDIO)
            {
                if (_audioOffsetInit)
                {
                    uint expected = _lastAudioOffset + ProtocolConstants.AUDIO_SAMPLES_PER_PACKET;
                    if (h.FrameId != expected && h.FrameId > expected)
                        Interlocked.Add(ref _audioLost, (h.FrameId - expected) / ProtocolConstants.AUDIO_SAMPLES_PER_PACKET);
                }
                _audioOffsetInit = true;
                _lastAudioOffset = h.FrameId;

                try
                {
                    _audioFile?.Write(payload);
                    Interlocked.Add(ref _audioBytes, payload.Length);
                    Interlocked.Increment(ref _audioPackets);
                }
                catch (IOException) { }
                continue;
            }

            var asm = _reassembler;
            if (asm is null) continue;

            var frame = asm.Add(span);
            if (frame is null) continue;

            using (frame)
            {
                try
                {
                    _videoFile?.Write(frame.Data);
                    Interlocked.Add(ref _videoBytes, frame.Length);
                    Interlocked.Increment(ref _videoFrames);
                    if (frame.IsKey) Interlocked.Increment(ref _keyFrames);
                }
                catch (IOException) { }
            }
        }
    }

    private static void StatsLoop()
    {
        long lastVideoFrames = 0;
        while (_mediaRun && !_stop)
        {
            Thread.Sleep(1000);
            if (!_mediaRun || _stop) break;

            _statsTicks++;
            if (_statsTicks == 3)
            {
                // 模拟电视端发现花屏，请求 IDR；Host 应回 keyframe_ack
                Send(new KeyframeReqMessage { Reason = "error" });
                Log("keyframe_req → Host");
            }

            long vf = Interlocked.Read(ref _videoFrames);
            long af = Interlocked.Read(ref _audioPackets);
            double recvFps = vf - lastVideoFrames;
            lastVideoFrames = vf;

            long dropped = _reassembler?.DroppedFrames ?? 0;
            double lostRate = vf + dropped > 0 ? dropped / (double)(vf + dropped) : 0;

            Send(new StatsMessage
            {
                Video = new VideoStats
                {
                    RecvFps = recvFps,
                    LostRate = lostRate,
                    DecQueue = 0,
                    BufFrames = _reassembler?.PendingFrames ?? 0,
                    DecMs = 4.0,
                },
                Audio = new AudioStats
                {
                    BufMs = 40,
                    Underrun = 0,
                    PlcPkts = 0,
                    LostRate = 0,
                },
                RttMs = 1,
                AvDriftMs = 0,
            });

            Log($"stats recv_fps={recvFps:0.0} frames={vf} key={Interlocked.Read(ref _keyFrames)} " +
                $"lost={lostRate * 100:0.00}% audio={af}pkt");
        }
    }

    private static void StopSession(string reason, bool printSummary)
    {
        if (!_mediaRun && _reassembler is null) return;
        _mediaRun = false;

        try { _media?.Close(); } catch { }
        Thread? mt = _mediaThread;
        Thread? st = _statsThread;
        _mediaThread = null;
        _statsThread = null;
        try { mt?.Join(500); } catch { }
        try { st?.Join(500); } catch { }

        long vf = Interlocked.Read(ref _videoFrames);
        long dropped = _reassembler?.DroppedFrames ?? 0;

        try { _reassembler?.Dispose(); } catch { }
        _reassembler = null;

        try { _videoFile?.Flush(); _videoFile?.Dispose(); } catch { }
        try { _audioFile?.Flush(); _audioFile?.Dispose(); } catch { }
        _videoFile = null;
        _audioFile = null;
        _media = null;

        if (printSummary && vf > 0)
        {
            Log($"--- 会话结束（{reason}）---");
            Log($"  视频帧 : {vf}（关键帧 {_keyFrames}）  {_videoBytes:N0} B");
            Log($"  音频包 : {_audioPackets}  {_audioBytes:N0} B  缺包 {_audioLost}");
            Log($"  丢帧   : {dropped}  产物：tvmock_video.h265 / tvmock_audio.pcm");
        }

        if (printSummary) PrintSessionTotals();
    }

    private static void PrintSessionTotals()
    {
        long vf = Interlocked.Read(ref _videoFrames);
        if (vf == 0) return;
        Log($"汇总：帧={vf} 字节={_videoBytes:N0} 关键帧={_keyFrames} 音频包={_audioPackets}");
    }

    private static void PrintTotals()
    {
        Log("=== tvmock 总计 ===");
        Log($"  视频帧 : {Interlocked.Read(ref _videoFrames)}（关键帧 {Interlocked.Read(ref _keyFrames)}）");
        Log($"  视频字节: {Interlocked.Read(ref _videoBytes):N0} B");
        Log($"  音频包 : {Interlocked.Read(ref _audioPackets)}  {Interlocked.Read(ref _audioBytes):N0} B  缺包 {Interlocked.Read(ref _audioLost)}");
        Log($"  产物   : {Path.Combine(_outDir, "tvmock_video.h265")}");
        Log($"           {Path.Combine(_outDir, "tvmock_audio.pcm")}");
    }

    // ==================================================================
    // 工具
    // ==================================================================

    private static bool ReadExact(NetworkStream s, byte[] buffer)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n;
            try { n = s.Read(buffer, off, buffer.Length - off); }
            catch (IOException) { return false; }
            catch (ObjectDisposedException) { return false; }
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    private static void Send(ControlMessage msg)
    {
        var stream = _ctlStream;
        if (stream is null) return;
        try
        {
            var frame = ControlCodec.EncodeFrame(msg);
            lock (SendLock)
            {
                stream.Write(frame, 0, frame.Length);
                stream.Flush();
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static string NewHex(int bytes) =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static string Short(string s) => s.Length <= 12 ? s : s[..12] + "…";

    private static void Log(string line)
    {
        lock (ConsoleLock)
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {line}");
        }
    }
}
