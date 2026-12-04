using System.Buffers;
using CTVLink.Protocol;

namespace CTVLink.Core.Media;

/// <summary>
/// 把一帧 Annex-B 数据切成 UDP 数据报（28B 包头 + ≤1360B 负载）。
///
/// 性能约定：整个 Packetize 只向 ArrayPool 租一次缓冲，分片循环内零分配；
/// 4K 关键帧约 300 片，覆盖了"一帧所有分片 2ms 内连续发出"的发送节奏要求。
/// seq 为视频独立空间，由本类自增。
/// </summary>
public sealed class VideoPacketizer : IVideoPacketizer
{
    private const int MaxFragPayload = ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX;

    private readonly uint _sessionId;
    private readonly byte _codec;
    private readonly FecEncoder? _fec;
    private readonly ArrayPool<byte> _pool;
    private uint _seq;

    public VideoPacketizer(uint sessionId, VideoCodec codec, FecEncoder? fec = null, ArrayPool<byte>? pool = null)
    {
        _sessionId = sessionId;
        _codec = (byte)codec;
        _fec = fec;
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    /// <summary>最近一次 Packetize 发出的数据分片数（不含 FEC 修复片）。</summary>
    public int LastFragCount { get; private set; }

    /// <summary>最近一次 Packetize 发出的 FEC 修复片数。</summary>
    public int LastRepairCount { get; private set; }

    public int Packetize(ReadOnlySpan<byte> annexB, uint frameId, bool isKey, uint tsMs, IDatagramSink sink)
    {
        if (annexB.IsEmpty)
        {
            LastFragCount = 0;
            LastRepairCount = 0;
            return 0;
        }

        int fragCnt = (annexB.Length + MaxFragPayload - 1) / MaxFragPayload;
        if (fragCnt > ushort.MaxValue)
            throw new ArgumentException($"单帧 {annexB.Length} 字节超过 {ushort.MaxValue} 片上限", nameof(annexB));

        var buf = _pool.Rent(MediaHeader.Size + MaxFragPayload);
        try
        {
            for (int i = 0; i < fragCnt; i++)
            {
                int off = i * MaxFragPayload;
                int len = Math.Min(MaxFragPayload, annexB.Length - off);

                var header = MediaHeader.CreateVideo(_sessionId, _seq++, frameId, (ushort)i,
                    (ushort)fragCnt, _codec, isKey, tsMs);
                header.WriteTo(buf);
                annexB.Slice(off, len).CopyTo(buf.AsSpan(MediaHeader.Size));

                sink.Send(buf.AsSpan(0, MediaHeader.Size + len));
            }
            LastRepairCount = _fec is null
                ? 0
                : _fec.EmitRepairs(annexB, _sessionId, _codec, frameId, tsMs, (ushort)fragCnt, ref _seq, sink);
        }
        finally
        {
            _pool.Return(buf);
        }

        LastFragCount = fragCnt;
        return fragCnt;
    }
}
