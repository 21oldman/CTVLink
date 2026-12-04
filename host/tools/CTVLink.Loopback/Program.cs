using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CTVLink.Core;
using CTVLink.Core.Media;
using CTVLink.Loopback;
using CTVLink.Protocol;

try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 重定向到文件时可能不支持 */ }

var exit = Cli.Run(args);
return exit;

internal static class Cli
{
    private const uint SessionId = 305419896;

    public static int Run(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        return cmd switch
        {
            "abi" => Abi(),
            "capture" => Capture(args),
            "packetize" => Packetize(args),
            "tvmock" => Tvmock.Run(args),
            "help" or "-h" or "--help" => Help(),
            _ => Unknown(cmd),
        };
    }

    private static int Help()
    {
        Console.WriteLine("""
            ctvloop — CTVLink 本机回环验证工具

            ctvloop abi
                打印原生 ABI 版本、可用编码器、音频设备状态、协议常量。
                用来在不开流的情况下确认原生层是否就绪。

            ctvloop capture --sec <n> [--size 1920x1080] [--fps 30] [--codec hevc|h264]
                            [--br 8000] [--udp] [--loss <pct>] [--no-audio] [--out <dir>]
                采集→编码→分包→（可选走真实 UDP 回环）→重组→落盘：
                  video.h265 / audio.pcm / capture.ctv / stats.csv
                用 ffprobe 校验产物即可判断链路是否正确。

            ctvloop tvmock [--out <dir>] [--seconds <n>] [--once]
                假电视：应答发现、自动配对、接收 UDP 媒体并落盘
                 tvmock_video.h265 / tvmock_audio.pcm。用于本机端到端联调。

            ctvloop packetize --in <annex-b> --out <dir> [--loss 0|2|5] [--fec on|off] [--udp]
                纯传输层验证（不依赖采集与编码）：拆帧→分包→（模拟丢包）→重组→落盘：
                  reassembled.h265 / stats.csv
                并与输入做逐字节比对，打印 IDENTICAL 或首处差异偏移。
                --udp 时真发到 127.0.0.1:47821 并自收，验证 socket 路径。
            """);
        return 0;
    }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine($"未知子命令: {cmd}（试 ctvloop help）");
        return 2;
    }

    private static int Abi()
    {
        Console.WriteLine($"CTVLink 原生层自检");
        Console.WriteLine($"  ABI 版本     : {NativeInfo.AbiVersion}");
        Console.WriteLine($"  单调时钟     : {NativeInfo.ClockNowMs()} ms");
        Console.WriteLine();

        var encoders = NativeEncoder.Enumerate();
        Console.WriteLine($"  可用编码器   : {encoders.Count} 个");
        foreach (var (name, codec, isHw, maxW, maxH) in encoders)
        {
            Console.WriteLine($"    {name,-14} {codec,-5} {(isHw ? "硬件" : "软件")}  max {maxW}x{maxH}");
        }
        if (encoders.Count == 0)
            Console.WriteLine("    (空 —— 原生层尚未实现探测，或本机无可用编码器)");

        Console.WriteLine();
        using var audio = NativeAudio.TryCreate(5, out var audioErr);
        if (audio is null)
            Console.WriteLine($"  音频         : 不可用 — {audioErr}");
        else
            Console.WriteLine($"  音频         : 可用（采集水位 {audio.LatencyMs} ms）");

        Console.WriteLine();
        Console.WriteLine("  协议常量");
        Console.WriteLine($"    magic=0x{ProtocolConstants.MAGIC:X4} version={ProtocolConstants.VERSION} header={ProtocolConstants.HEADER_SIZE}B");
        Console.WriteLine($"    video frag payload={ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX}B  audio payload={ProtocolConstants.AUDIO_PAYLOAD}B/{ProtocolConstants.AUDIO_PACKET_MS}ms");
        Console.WriteLine($"    ports control={ProtocolConstants.PORT_CONTROL} media={ProtocolConstants.PORT_MEDIA} discovery={ProtocolConstants.PORT_DISCOVERY}");
        Console.WriteLine($"    audio {ProtocolConstants.AUDIO_RATE}Hz/{ProtocolConstants.AUDIO_BITS}bit/{ProtocolConstants.AUDIO_CH}ch  samples/pkt={ProtocolConstants.AUDIO_SAMPLES_PER_PACKET}");

        return 0;
    }

    private static int Capture(string[] args)
    {
        Console.Error.WriteLine("capture 尚未实现（B1/B2 阶段填充）");
        return 3;
    }

    // ─────────────────────────────────────────────────────────────────────
    // packetize：纯传输层验证
    // ─────────────────────────────────────────────────────────────────────

    private sealed class FrameStat
    {
        public uint FrameId;
        public int Nals;
        public int Frags;
        public long SentBytes;
        public int Lost;
        public int FecLost;
        public int FecRecovered;
        public int Nack;
        public int NackFixed;
        public int RecvAll;
        public int Expected;
        public bool Ok;
        public bool Key;
    }

    private static int Packetize(string[] args)
    {
        string? inPath = null, outDir = null;
        double lossPct = 0;
        bool fecOn = true, useUdp = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--in" when i + 1 < args.Length:
                    inPath = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outDir = args[++i];
                    break;
                case "--loss" when i + 1 < args.Length:
                    if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out lossPct))
                    {
                        Console.Error.WriteLine("--loss 需要数字（百分比）");
                        return 2;
                    }
                    break;
                case "--fec" when i + 1 < args.Length:
                    fecOn = args[++i].Equals("on", StringComparison.OrdinalIgnoreCase);
                    break;
                case "--udp":
                    useUdp = true;
                    break;
                default:
                    Console.Error.WriteLine($"未知参数: {args[i]}");
                    return 2;
            }
        }

        if (inPath is null || outDir is null)
        {
            Console.Error.WriteLine("用法: ctvloop packetize --in <annex-b> --out <dir> [--loss 0|2|5] [--fec on|off] [--udp]");
            return 2;
        }
        if (!File.Exists(inPath))
        {
            Console.Error.WriteLine($"输入文件不存在: {inPath}");
            return 2;
        }

        var input = File.ReadAllBytes(inPath);
        if (input.Length == 0)
        {
            Console.Error.WriteLine("输入文件为空");
            return 2;
        }

        var codec = AnnexBParser.DetectCodec(input);
        var frames = AnnexBParser.SplitFrames(input, codec);
        if (frames.Count == 0)
        {
            Console.Error.WriteLine("未找到 Annex-B 起始码，无法拆帧");
            return 3;
        }

        // 丢包率 >5% 切 K=4（开销 25%），否则 K=8（开销 12.5%）
        int fecK = lossPct > 5.0 ? 4 : ProtocolConstants.FEC_BLOCK_SIZE;
        Directory.CreateDirectory(outDir);

        Console.WriteLine($"输入        : {Path.GetFileName(inPath)}  {input.Length:N0} B  codec={codec}  frames={frames.Count}");
        Console.WriteLine($"参数        : loss={lossPct:0.##}%  fec={(fecOn ? $"on(K={fecK})" : "off")}  path={(useUdp ? "udp" : "memory")}");

        using var reassembler = new FrameReassembler(frameTimeoutMs: 500, maxPendingFrames: 4, fecBlockSize: fecK);
        using var nackCache = new NackCache(capacity: 16384, windowMs: 1000);
        var fec = new FecEncoder { Enabled = fecOn, BlockSize = fecK };
        var packetizer = new VideoPacketizer(SessionId, codec, fec);

        var inline = new InlineSink();
        IDatagramSink transport = inline;
        UdpMediaSink? udpSink = null;
        Socket? receiver = null;
        try
        {
            if (useUdp)
            {
                var target = new IPEndPoint(IPAddress.Loopback, ProtocolConstants.PORT_MEDIA);
                receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    receiver.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer, 8 * 1024 * 1024);
                    receiver.Bind(target);
                }
                catch (SocketException ex)
                {
                    Console.Error.WriteLine($"绑定 127.0.0.1:{ProtocolConstants.PORT_MEDIA} 失败: {ex.Message}");
                    return 3;
                }
                udpSink = new UdpMediaSink(target);
                transport = udpSink;
            }

            using var tee = new TeeSink(transport, nackCache);

            var stats = new FrameStat[frames.Count];
            for (int i = 0; i < stats.Length; i++) stats[i] = new FrameStat { FrameId = (uint)i };
            var framesData = new byte[]?[frames.Count];

            int curIdx = -1;
            int keyMismatch = 0;
            var rnd = new Random(1234);

            void OnDatagram(ReadOnlySpan<byte> dgram)
            {
                if (curIdx < 0) return;
                if (!MediaHeader.TryParse(dgram, out var h)) return;
                var st = stats[curIdx];
                st.RecvAll++;

                if (lossPct > 0 && rnd.NextDouble() * 100.0 < lossPct)
                {
                    if (h.Type == ProtocolConstants.TYPE_VIDEO) st.Lost++;
                    else st.FecLost++;
                    return;
                }

                var done = reassembler.Add(dgram);
                if (done is not null) Keep(done);
            }

            void Keep(ReassembledFrame f)
            {
                if (f.FrameId < framesData.Length)
                {
                    framesData[f.FrameId] = f.Data.ToArray();
                    stats[f.FrameId].FecRecovered = f.FecRecovered;
                    if (f.IsKey != stats[f.FrameId].Key) keyMismatch++; // KEYFRAME 标志往返校验
                }
                f.Dispose();
            }

            inline.Handler = OnDatagram;

            var drainBuf = new byte[ProtocolConstants.UDP_PAYLOAD_MAX * 4];

            // 预热：把分包 / FEC / 重组 / NACK 缓存的 JIT 编译从计时区间排除
            // （300 片 ≈ 4K 关键帧规模，逐级跑一遍足够进入稳态）
            {
                var warm = new byte[ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX * 300];
                using var warmRe = new FrameReassembler(500, 4, fecK);
                using var warmCache = new NackCache(1024, 1000);
                var warmInline = new InlineSink();
                using var warmTee = new TeeSink(warmInline, warmCache);
                warmInline.Handler = d =>
                {
                    var f = warmRe.Add(d);
                    f?.Dispose();
                };
                for (int w = 0; w < 2; w++)
                    packetizer.Packetize(warm, uint.MaxValue, true, 0, warmTee);
            }

            long totalPacketUs = 0, maxPacketUs = 0;
            var sw = Stopwatch.StartNew();

            for (int i = 0; i < frames.Count; i++)
            {
                curIdx = i;
                var st = stats[i];
                var fr = frames[i];
                st.Nals = fr.NalCount;
                st.Key = fr.IsKey;

                long bytesBefore = tee.Bytes;
                long t0 = Stopwatch.GetTimestamp();
                int frags = packetizer.Packetize(input.AsSpan(fr.Offset, fr.Length), (uint)i, fr.IsKey,
                    (uint)sw.ElapsedMilliseconds, tee);
                long us = (long)(Stopwatch.GetElapsedTime(t0).TotalMicroseconds);

                st.Frags = frags;
                st.Expected = frags + packetizer.LastRepairCount;
                st.SentBytes = tee.Bytes - bytesBefore;
                totalPacketUs += us;
                if (us > maxPacketUs) maxPacketUs = us;

                if (useUdp)
                {
                    long deadline = Environment.TickCount64 + 1000;
                    while (st.RecvAll < st.Expected && Environment.TickCount64 < deadline)
                    {
                        if (receiver!.Available > 0)
                        {
                            int n = receiver.Receive(drainBuf);
                            OnDatagram(drainBuf.AsSpan(0, n));
                        }
                        else
                        {
                            Thread.SpinWait(200);
                        }
                    }
                }

                // 缺片清单 → NACK → 从发送缓存重传（重传直达重组器，不再过一次随机丢包）
                var missing = reassembler.GetMissing((uint)i);
                if (missing.Count > 0)
                {
                    st.Nack = missing.Count;
                    foreach (var idx in missing)
                    {
                        if (nackCache.TryGet((uint)i, idx, out var mem))
                        {
                            var done = reassembler.Add(mem.Span);
                            if (done is not null) Keep(done);
                        }
                    }
                    st.NackFixed = missing.Count - reassembler.GetMissing((uint)i).Count;
                }

                st.Ok = framesData[i] is not null;
                if (!st.Ok)
                {
                    st.FecRecovered = reassembler.GetFecRecovered((uint)i);
                    reassembler.DropFrame((uint)i);
                }
            }

            sw.Stop();
            curIdx = -1;
            reassembler.Sweep();

            // ── 统计 ────────────────────────────────────────────────
            var csv = new StringBuilder();
            csv.AppendLine("frame_id,nals,frags,sent_bytes,lost,recovered_by_fec,nack,reassembled_ok");
            long totalBytes = 0, totalFrags = 0, totalRepairs = 0, totalLost = 0, totalFecLost = 0,
                totalFecRec = 0, totalNack = 0, totalNackFixed = 0, totalNals = 0;
            int keyFrames = 0;
            int okFrames = 0;
            foreach (var st in stats)
            {
                csv.Append(st.FrameId).Append(',')
                    .Append(st.Nals).Append(',')
                    .Append(st.Frags).Append(',')
                    .Append(st.SentBytes).Append(',')
                    .Append(st.Lost).Append(',')
                    .Append(st.FecRecovered).Append(',')
                    .Append(st.Nack).Append(',')
                    .Append(st.Ok ? '1' : '0').AppendLine();

                totalNals += st.Nals;
                totalFrags += st.Frags;
                totalRepairs += st.Expected - st.Frags;
                totalBytes += st.SentBytes;
                totalLost += st.Lost;
                totalFecLost += st.FecLost;
                totalFecRec += st.FecRecovered;
                totalNack += st.Nack;
                totalNackFixed += st.NackFixed;
                if (st.Ok) okFrames++;
                if (st.Key) keyFrames++;
            }

            var outPath = Path.Combine(outDir, "reassembled.h265");
            var statsPath = Path.Combine(outDir, "stats.csv");
            using (var fs = File.Create(outPath))
            {
                foreach (var d in framesData)
                    if (d is not null) fs.Write(d, 0, d.Length);
            }
            File.WriteAllText(statsPath, csv.ToString(), new UTF8Encoding(false));

            // ── 逐字节一致性校验 ────────────────────────────────────
            // 帧区间首尾相接覆盖整个输入，所以"所有帧都重组成功"应当等于"逐字节还原"。
            // 任何一帧缺失，就从它应有的起始偏移开始算差异。
            long written = 0;
            foreach (var d in framesData) if (d is not null) written += d.Length;

            long diff = -1;
            long pos = 0;
            foreach (var d in framesData)
            {
                if (diff >= 0) break;
                if (d is null || pos + d.Length > input.Length)
                {
                    diff = pos;
                    break;
                }
                var seg = input.AsSpan((int)pos, d.Length);
                for (int k = 0; k < d.Length; k++)
                {
                    if (seg[k] != d[k]) { diff = pos + k; break; }
                }
                pos += d.Length;
            }
            if (diff < 0 && pos != input.Length) diff = pos;

            // ── 控制台汇总 ──────────────────────────────────────────
            Console.WriteLine();
            Console.WriteLine("=== packetize 统计 ===");
            Console.WriteLine($"  帧数            : {frames.Count}  (关键帧 {keyFrames}, KEYFRAME 标志不一致 {keyMismatch})");
            Console.WriteLine($"  NAL 总数        : {totalNals:N0}");
            Console.WriteLine($"  数据分片        : {totalFrags:N0}  (平均 {totalFrags / (double)frames.Count:0.0} 片/帧)");
            Console.WriteLine($"  FEC 修复片      : {totalRepairs:N0}");
            Console.WriteLine($"  发送字节        : {totalBytes:N0} B");
            Console.WriteLine($"  模拟丢包        : {lossPct:0.##}%  数据片 {totalLost:N0} / {totalFrags:N0}, FEC 片 {totalFecLost:N0}");
            Console.WriteLine($"  FEC 恢复        : {totalFecRec:N0} 片");
            Console.WriteLine($"  NACK            : 请求 {totalNack:N0} 片, 补回 {totalNackFixed:N0} 片");
            Console.WriteLine($"  重组成功        : {okFrames}/{frames.Count}  ({100.0 * okFrames / frames.Count:0.0}%)");
            Console.WriteLine($"  Packetize 耗时  : 总 {totalPacketUs / 1000.0:0.00} ms, 平均 {totalPacketUs / 1000.0 / frames.Count:0.000} ms/帧, 峰值 {maxPacketUs / 1000.0:0.000} ms/帧");
            if (useUdp && udpSink is not null)
            {
                Console.WriteLine($"  UDP 出口        : {udpSink.DatagramsSent:N0} 包 / {udpSink.BytesSent:N0} B, 错误 {udpSink.SendErrors}");
            }
            Console.WriteLine($"  产物            : {outPath}");
            Console.WriteLine($"                    {statsPath}");
            Console.WriteLine();
            if (diff < 0 && written == input.Length)
            {
                Console.WriteLine($"一致性          : IDENTICAL ({written:N0} B)");
                return 0;
            }

            Console.WriteLine($"一致性          : DIFF at offset {diff} (input={input.Length:N0} B, out={written:N0} B)");
            return 4;
        }
        finally
        {
            receiver?.Dispose();
            udpSink?.Dispose();
        }
    }
}

internal delegate void DatagramHandler(ReadOnlySpan<byte> datagram);

/// <summary>内存直连出口：在 Send 内同步把数据报交给接收侧处理，零拷贝、零队列。</summary>
internal sealed class InlineSink : IDatagramSink
{
    public DatagramHandler? Handler;

    public void Send(ReadOnlySpan<byte> datagram) => Handler?.Invoke(datagram);
}

/// <summary>
/// 发送侧装饰器：先把数据报塞进 NACK 重传缓存（与真实 Host 一致，缓存的是"已发"内容），
/// 再交给实际传输（内存 / UDP）。顺带统计发出的字节数与包数。
/// </summary>
internal sealed class TeeSink : IDatagramSink, IDisposable
{
    private readonly IDatagramSink _inner;
    private readonly NackCache _cache;

    public TeeSink(IDatagramSink inner, NackCache cache)
    {
        _inner = inner;
        _cache = cache;
    }

    public long Bytes { get; private set; }
    public long Datagrams { get; private set; }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        _cache.Add(datagram);
        _inner.Send(datagram);
        Bytes += datagram.Length;
        Datagrams++;
    }

    public void Dispose() { }
}
