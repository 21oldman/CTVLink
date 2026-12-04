using System.Buffers.Binary;

namespace CTVLink.Protocol;

/// <summary>
/// 媒体包 28 字节包头。字段偏移与 shared/protocol.md 第 2.1 节严格一致。
/// 用 BinaryPrimitives 逐字段读写，不做结构体整块映射 —— 后者依赖运行时布局，
/// 是跨语言协议实现里最容易静默错位的地方。
/// </summary>
public readonly record struct MediaHeader
{
    public const int Size = ProtocolConstants.HEADER_SIZE;

    public ushort Magic { get; init; }
    public byte Version { get; init; }
    public byte Type { get; init; }
    public uint SessionId { get; init; }
    public uint Seq { get; init; }
    public uint FrameId { get; init; }
    public ushort FragIdx { get; init; }
    public ushort FragCnt { get; init; }
    public byte Flags { get; init; }
    public byte Codec { get; init; }
    public ushort Reserved { get; init; }
    public uint TsMs { get; init; }

    public bool IsKeyFrame => (Flags & ProtocolConstants.FLAG_KEYFRAME) != 0;
    public bool IsFecRepair => (Flags & ProtocolConstants.FLAG_FEC_REPAIR) != 0;
    public bool IsLastFrag => (Flags & ProtocolConstants.FLAG_FEC_BLOCK_END) != 0;

    /// <summary>解析包头。magic/version 不符或长度不足返回 false（调用方应静默丢弃）。</summary>
    public static bool TryParse(ReadOnlySpan<byte> src, out MediaHeader h)
    {
        h = default;
        if (src.Length < Size) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(src) != (ushort)ProtocolConstants.MAGIC) return false;

        var version = src[2];
        if (version != ProtocolConstants.VERSION) return false;

        h = new MediaHeader
        {
            Magic = (ushort)ProtocolConstants.MAGIC,
            Version = version,
            Type = src[3],
            SessionId = BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            Seq = BinaryPrimitives.ReadUInt32LittleEndian(src[8..]),
            FrameId = BinaryPrimitives.ReadUInt32LittleEndian(src[12..]),
            FragIdx = BinaryPrimitives.ReadUInt16LittleEndian(src[16..]),
            FragCnt = BinaryPrimitives.ReadUInt16LittleEndian(src[18..]),
            Flags = src[20],
            Codec = src[21],
            Reserved = BinaryPrimitives.ReadUInt16LittleEndian(src[22..]),
            TsMs = BinaryPrimitives.ReadUInt32LittleEndian(src[24..]),
        };
        return true;
    }

    /// <summary>写入包头。dst 至少 Size 字节。</summary>
    public void WriteTo(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)ProtocolConstants.MAGIC);
        dst[2] = (byte)ProtocolConstants.VERSION;
        dst[3] = Type;
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[8..], Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[12..], FrameId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[16..], FragIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[18..], FragCnt);
        dst[20] = Flags;
        dst[21] = Codec;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[22..], Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[24..], TsMs);
    }

    public byte[] ToArray()
    {
        var buf = new byte[Size];
        WriteTo(buf);
        return buf;
    }

    public static MediaHeader CreateVideo(uint sessionId, uint seq, uint frameId, ushort fragIdx,
        ushort fragCnt, byte codec, bool keyFrame, uint tsMs) => new()
    {
        Magic = (ushort)ProtocolConstants.MAGIC,
        Version = (byte)ProtocolConstants.VERSION,
        Type = (byte)ProtocolConstants.TYPE_VIDEO,
        SessionId = sessionId,
        Seq = seq,
        FrameId = frameId,
        FragIdx = fragIdx,
        FragCnt = fragCnt,
        Flags = keyFrame ? (byte)ProtocolConstants.FLAG_KEYFRAME : (byte)0,
        Codec = codec,
        Reserved = 0,
        TsMs = tsMs,
    };

    public static MediaHeader CreateAudio(uint sessionId, uint seq, uint sampleOffset, uint tsMs) => new()
    {
        Magic = (ushort)ProtocolConstants.MAGIC,
        Version = (byte)ProtocolConstants.VERSION,
        Type = (byte)ProtocolConstants.TYPE_AUDIO,
        SessionId = sessionId,
        Seq = seq,
        FrameId = sampleOffset,
        FragIdx = 0,
        FragCnt = 1,
        Flags = 0,
        Codec = 0,
        Reserved = 0,
        TsMs = tsMs,
    };
}
