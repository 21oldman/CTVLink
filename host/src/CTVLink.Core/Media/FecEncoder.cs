using System.Buffers;
using CTVLink.Protocol;

namespace CTVLink.Core.Media;

/// <summary>
/// XOR 前向纠错编码器。每 K 个连续数据分片生成 1 个修复分片（type=3）。
/// 修复片负载长度 = 块内最长数据片负载，短片按 0 补齐后逐字节 XOR，
/// 因此块内任意"单个"丢包都可由修复片还原。
///
/// 与协议第 2.2 节对应：K 默认 8（开销 12.5%），丢包率 &gt;5% 时切 4（开销 25%）。
/// 音频包不参与 FEC。修复片只置 FLAG_FEC_REPAIR。
/// </summary>
public sealed class FecEncoder
{
    private const int MaxFragPayload = ProtocolConstants.VIDEO_FRAG_PAYLOAD_MAX;

    private int _blockSize = ProtocolConstants.FEC_BLOCK_SIZE;

    /// <summary>丢包率 &lt;0.1% 时应关闭以省带宽。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>一个 FEC 块覆盖的数据分片数，默认 8；弱网切 4。</summary>
    public int BlockSize
    {
        get => _blockSize;
        set => _blockSize = Math.Clamp(value, 2, 32);
    }

    /// <summary>
    /// 为一帧的所有数据分片生成修复片并发出。seq 由调用方（packetizer）持有，
    /// 修复片与数据片共用同一 seq 空间，发出后 <paramref name="seq"/> 前移。
    /// </summary>
    /// <returns>发出的修复片数量。</returns>
    public int EmitRepairs(ReadOnlySpan<byte> frame, uint sessionId, byte codec, uint frameId,
        uint tsMs, ushort fragCnt, ref uint seq, IDatagramSink sink)
    {
        if (!Enabled || fragCnt < 2 || frame.IsEmpty) return 0;

        int k = _blockSize;
        var pool = ArrayPool<byte>.Shared;
        byte[] buf = pool.Rent(MediaHeader.Size + MaxFragPayload);
        int sent = 0;
        try
        {
            for (int blockStart = 0; blockStart < fragCnt; blockStart += k)
            {
                int blockEnd = Math.Min(blockStart + k, fragCnt);

                // 单分片的块做 FEC 是 100% 开销，收益与直接重传无异 —— 跳过
                if (blockEnd - blockStart < 2) break;

                // 块内最长片：块首片一定不是帧尾短片（单片的块已跳过），恒为 1360
                int maxLen = FragmentLength(frame.Length, fragCnt, blockStart);
                var payload = buf.AsSpan(MediaHeader.Size, maxLen);
                payload.Clear();

                for (int i = blockStart; i < blockEnd; i++)
                {
                    int off = i * MaxFragPayload;
                    int len = FragmentLength(frame.Length, fragCnt, i);
                    var src = frame.Slice(off, len);
                    var dst = payload[..len];
                    for (int j = 0; j < len; j++) dst[j] ^= src[j];
                }

                var header = MediaHeader.CreateVideo(sessionId, seq++, frameId, (ushort)blockStart,
                    fragCnt, codec, keyFrame: false, tsMs) with
                {
                    Type = (byte)ProtocolConstants.TYPE_FEC,
                    Flags = (byte)ProtocolConstants.FLAG_FEC_REPAIR,
                };
                header.WriteTo(buf);
                sink.Send(buf.AsSpan(0, MediaHeader.Size + maxLen));
                sent++;
            }
        }
        finally
        {
            pool.Return(buf);
        }
        return sent;
    }

    private static int FragmentLength(int frameLength, int fragCnt, int fragIdx)
    {
        if (fragIdx < fragCnt - 1) return MaxFragPayload;
        int last = frameLength - MaxFragPayload * (fragCnt - 1);
        return Math.Clamp(last, 1, MaxFragPayload);
    }
}
