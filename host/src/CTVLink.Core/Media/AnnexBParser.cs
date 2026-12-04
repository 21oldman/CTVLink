namespace CTVLink.Core.Media;

/// <summary>
/// 一个 NAL 单元在原始码流中的位置。所有偏移都相对于传入的 ReadOnlySpan 起点。
/// </summary>
/// <param name="StartCodeOffset">起始码（00 00 01 或 00 00 00 01）的首字节偏移。</param>
/// <param name="PayloadOffset">NAL header 首字节偏移（起始码之后）。</param>
/// <param name="PayloadLength">NAL 负载长度（不含起始码，尾部填充 0 已裁掉）。</param>
/// <param name="Type">H.264 为 5bit nal_unit_type；H.265 为 6bit nal_unit_type。</param>
/// <param name="IsVcl">是否 VCL（承载图像数据）NAL。</param>
public readonly record struct NalUnit(int StartCodeOffset, int PayloadOffset, int PayloadLength, byte Type, bool IsVcl)
{
    public int EndOffset => PayloadOffset + PayloadLength;
}

/// <summary>
/// 一"帧"（访问单元）在码流中的区间。<see cref="Offset"/>/<see cref="Length"/> 覆盖到下一个帧起点，
/// 因此所有帧的区间严格首尾相接、完整覆盖输入 —— 重组结果可以逐字节还原输入。
/// </summary>
public readonly record struct AnnexBFrame(int Offset, int Length, bool IsKey, int NalCount);

/// <summary>
/// Annex-B 码流扫描器。零分配、只读，按 start code 迭代 NAL 单元。
/// </summary>
public ref struct NalScanner
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly VideoCodec _codec;
    private int _pos;

    public NalScanner(ReadOnlySpan<byte> data, VideoCodec codec)
    {
        _data = data;
        _codec = codec;
        _pos = 0;
    }

    public bool Next(out NalUnit nal)
    {
        nal = default;
        int len = _data.Length;

        while (true)
        {
            // 找起始码 00 00 01
            int start = -1;
            for (int i = _pos; i + 3 <= len; i++)
            {
                if (_data[i] == 0 && _data[i + 1] == 0 && _data[i + 2] == 1)
                {
                    start = i;
                    break;
                }
            }
            if (start < 0)
            {
                _pos = len;
                return false;
            }

            int payloadStart = start + 3;

            // 起始码可能带前导 0（00 00 00 01）。这些 0 属于"下一帧的开头"而不是"上一帧的结尾"：
            // NAL 负载本身不以 0 结尾（下面会裁），所以把整段 0 一起算进起始码，
            // 帧尾就一定落在非 0 字节上 —— 这让 FEC 还原帧尾短片时"裁尾部补 0"是无损的。
            int scStart = start;
            while (scStart > 0 && _data[scStart - 1] == 0) scStart--;
            int end = len;
            for (int j = payloadStart; j + 3 <= len; j++)
            {
                if (_data[j] == 0 && _data[j + 1] == 0 && _data[j + 2] == 1)
                {
                    end = j;
                    break;
                }
            }

            // 裁掉尾部 0：这些是下一段 4 字节起始码的前导 0 / cabac_zero_word，不属于 NAL 负载
            while (end > payloadStart && _data[end - 1] == 0) end--;

            int payloadLen = end - payloadStart;
            _pos = end > payloadStart ? end : payloadStart;
            if (payloadLen <= 0) continue; // 空的 00 00 01 00 00 01 序列，跳过

            byte b0 = _data[payloadStart];
            byte type = _codec == VideoCodec.Hevc
                ? (byte)((b0 >> 1) & 0x3F)
                : (byte)(b0 & 0x1F);
            bool vcl = _codec == VideoCodec.Hevc
                ? type <= 31
                : type is >= 1 and <= 5;

            nal = new NalUnit(scStart, payloadStart, payloadLen, type, vcl);
            return true;
        }
    }
}

/// <summary>
/// H.264 / H.265 Annex-B 解析：识别起始码、枚举 NAL、按访问单元划帧边界。
/// 不解析 SPS/PPS 内容，只做边界划分与关键帧判定 —— 这是分包与跨端校验的基础设施。
/// </summary>
public static class AnnexBParser
{
    /// <summary>
    /// 猜测码流类型。两条硬证据优先，其余靠参数集计数兜底：
    /// <list type="bullet">
    /// <item>H.265 的 <c>nuh_temporal_id_plus1</c> 恒 ≥ 1；一旦某个 NAL 低 3 位为 0，就不可能是合法 H.265。</item>
    /// <item>H.265 的参数集是 VPS/SPS/PPS = 0x40/0x42/0x44，且 layer_id=0、temporal_id=1（第二字节为 0x01）。</item>
    /// </list>
    /// 不能只看"类型位"打分：H.264 的 0x41（非 IDR 参考片）按 6bit 读正好是 32（VPS），极易误判。
    /// </summary>
    public static VideoCodec DetectCodec(ReadOnlySpan<byte> data)
    {
        int h264Ps = 0, hevcPs = 0;
        bool temporalZero = false;

        var sc = new NalScanner(data, VideoCodec.Hevc);
        int seen = 0;
        while (seen < 64 && sc.Next(out var nal))
        {
            seen++;
            if (nal.PayloadLength < 2) continue;

            byte b0 = data[nal.PayloadOffset];
            byte b1 = data[nal.PayloadOffset + 1];

            if ((b1 & 0x07) == 0) temporalZero = true;                       // 非法 H.265
            if ((b0 is 0x40 or 0x42 or 0x44) && b1 == 0x01) hevcPs++;        // VPS / SPS / PPS
            if (((b0 & 0x1F) is 7 or 8) && (b0 & 0x60) != 0) h264Ps++;       // SPS / PPS（nal_ref_idc != 0）
        }

        if (hevcPs > 0 && !temporalZero) return VideoCodec.Hevc;
        if (h264Ps > 0) return VideoCodec.H264;
        return temporalZero ? VideoCodec.H264 : VideoCodec.Hevc;
    }

    /// <summary>
    /// 把码流拆成帧边界。返回的区间首尾相接覆盖整个 span（含首尾可能的填充/垃圾字节），
    /// 因此把所有区间依次拼接必然得到原始输入。
    /// </summary>
    public static List<AnnexBFrame> SplitFrames(ReadOnlySpan<byte> data, VideoCodec? codec = null)
    {
        var c = codec ?? DetectCodec(data);
        var frames = new List<AnnexBFrame>(64);
        if (data.IsEmpty) return frames;

        int frameStart = 0;
        int pendingPrefix = -1;   // 当前帧最后一个 VCL 之后出现的第一个非 VCL NAL 的位置
        bool frameHasVcl = false;
        bool frameKey = false;

        var sc = new NalScanner(data, c);
        while (sc.Next(out var nal))
        {
            if (nal.IsVcl)
            {
                if (IsFirstSliceOfPicture(data, nal, c))
                {
                    int newStart = pendingPrefix >= 0 ? pendingPrefix : nal.StartCodeOffset;
                    if (frameHasVcl && newStart > frameStart)
                    {
                        // 收口上一帧；newStart 之后的非 VCL（AUD/SPS/PPS/SEI）归入新帧
                        frames.Add(new AnnexBFrame(frameStart, newStart - frameStart, frameKey, 0));
                        frameStart = newStart;
                        frameKey = false;
                    }
                    frameHasVcl = true;
                }
                else if (!frameHasVcl)
                {
                    frameHasVcl = true;
                }

                if (IsKeyNal(c, nal.Type)) frameKey = true;
                pendingPrefix = -1;
            }
            else if (pendingPrefix < 0)
            {
                pendingPrefix = nal.StartCodeOffset;
            }
        }

        if (frameStart < data.Length)
            frames.Add(new AnnexBFrame(frameStart, data.Length - frameStart, frameKey, 0));

        return frames.Count == 0 ? frames : CountNals(data, c, frames);
    }

    private static List<AnnexBFrame> CountNals(ReadOnlySpan<byte> data, VideoCodec codec, List<AnnexBFrame> frames)
    {
        int fi = 0;
        int count = 0;
        var sc = new NalScanner(data, codec);
        while (sc.Next(out var nal))
        {
            while (fi < frames.Count && nal.StartCodeOffset >= frames[fi].Offset + frames[fi].Length)
            {
                frames[fi] = frames[fi] with { NalCount = count };
                count = 0;
                fi++;
            }
            if (fi >= frames.Count) break;
            count++;
        }
        if (fi < frames.Count) frames[fi] = frames[fi] with { NalCount = count };
        return frames;
    }

    /// <summary>是否为整幅图像的第一个 slice（决定"新帧开始"）。</summary>
    private static bool IsFirstSliceOfPicture(ReadOnlySpan<byte> data, in NalUnit nal, VideoCodec codec)
    {
        if (codec == VideoCodec.Hevc)
        {
            // NAL header 2 字节，随后 first_slice_segment_in_pic_flag 位于 bit7
            if (nal.PayloadLength < 3) return true;
            return (data[nal.PayloadOffset + 2] & 0x80) != 0;
        }

        // H.264: 跳过 1 字节 NAL header，读 ue(v) first_mb_in_slice，值为 0 表示首片
        if (nal.PayloadLength < 2) return true;
        int totalBits = nal.PayloadLength * 8;
        int bit = 8;
        int zeros = 0;
        while (bit < totalBits)
        {
            int b = (data[nal.PayloadOffset + (bit >> 3)] >> (7 - (bit & 7))) & 1;
            if (b == 1) break;
            zeros++;
            bit++;
        }
        if (bit >= totalBits) return true; // 截断/异常，保守当作新帧起点
        return zeros == 0;
    }

    // H.265: 16..18 BLA, 19/20 IDR, 21 CRA —— 都可作为解码起点
    private static bool IsKeyNal(VideoCodec codec, byte type) =>
        codec == VideoCodec.Hevc ? type is >= 16 and <= 21 : type == 5;
}
