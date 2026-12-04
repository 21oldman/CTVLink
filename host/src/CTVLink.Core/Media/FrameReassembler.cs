using System.Buffers;
using CTVLink.Protocol;

namespace CTVLink.Core.Media;

/// <summary>重组完成的一帧。缓冲来自 ArrayPool，用完必须 Dispose。</summary>
public sealed class ReassembledFrame : IDisposable
{
    private readonly ArrayPool<byte> _pool;
    private byte[]? _buffer;

    internal ReassembledFrame(ArrayPool<byte> pool, uint frameId, bool isKey, byte codec, uint tsMs,
        int length, byte[] buffer, int fecRecovered)
    {
        _pool = pool;
        FrameId = frameId;
        IsKey = isKey;
        Codec = codec;
        TsMs = tsMs;
        Length = length;
        _buffer = buffer;
        FecRecovered = fecRecovered;
    }

    public uint FrameId { get; }
    public bool IsKey { get; }
    public byte Codec { get; }
    public uint TsMs { get; }
    public int Length { get; }

    /// <summary>本帧由 FEC 修复片补回的分片数。</summary>
    public int FecRecovered { get; }

    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(ReassembledFrame));

    public ReadOnlySpan<byte> Data => Buffer.AsSpan(0, Length);

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b is not null) _pool.Return(b);
    }
}

/// <summary>
/// 接收侧按 (frame_id, frag_idx) 位图重组一帧。
///
/// - 乱序、重复安全：位图去重，重复片直接丢弃；
/// - FEC：块内只缺 1 片时用修复片 XOR 还原（单丢包恢复），修复块大小可从修复片的
///   frag_idx 间距自动推断（默认 8，弱网时发送端会切 4）；
/// - 超时：超过 frameTimeoutMs 仍未凑齐的帧被丢弃并计入 DroppedFrames；
/// - 缺片清单：<see cref="GetMissing"/> 供上层构造 NACK。
///
/// 关键细节：FEC 修复片长度按块内最长片对齐，若丢的是帧内最后一片（唯一可能短于 1360
/// 的片），还原后需裁掉尾部补 0。Annex-B 的 NAL 以 rbsp_stop_one_bit 结尾，负载末字节
/// 必非 0，因此这种裁剪是无损的。
/// </summary>
public sealed class FrameReassembler : IDisposable
{
    private sealed class State
    {
        public uint FrameId;
        public ushort FragCnt;
        public byte Codec;
        public bool IsKey;
        public uint TsMs;
        public long FirstAtMs;
        public byte[]?[] Payloads = Array.Empty<byte[]?>();
        public int[] Lengths = Array.Empty<int>();
        public bool[] Have = Array.Empty<bool>();
        public int HaveCount;
        public byte[]?[] Repairs = Array.Empty<byte[]?>();
        public int[] RepairLengths = Array.Empty<int>();
        public int FirstRepairIdx = -1;
        public int BlockSize = ProtocolConstants.FEC_BLOCK_SIZE;
        public int FecRecovered;
    }

    /// <summary>已结束（无论完成还是超时丢弃）的帧 id 历史。迟到的数据报不得重建状态。</summary>
    private readonly HashSet<uint> _closed = new();
    private readonly Queue<uint> _closedOrder = new();
    private const int ClosedHistory = 256;

    private readonly Dictionary<uint, State> _frames = new();
    private readonly Queue<uint> _order = new();
    private readonly ArrayPool<byte> _pool;
    private long _fecRecovered;
    private long _dropped;
    private long _invalid;
    private bool _disposed;

    public FrameReassembler(int frameTimeoutMs = 300, int maxPendingFrames = 16, int fecBlockSize = ProtocolConstants.FEC_BLOCK_SIZE)
    {
        FrameTimeoutMs = Math.Max(1, frameTimeoutMs);
        MaxPendingFrames = Math.Max(1, maxPendingFrames);
        FecBlockSize = Math.Clamp(fecBlockSize, 2, 32);
        _pool = ArrayPool<byte>.Shared;
    }

    public int FrameTimeoutMs { get; set; }

    public int MaxPendingFrames { get; set; }

    /// <summary>发送端使用的 FEC 块大小提示（实际会按修复片间距自动修正）。</summary>
    public int FecBlockSize { get; set; }

    public int PendingFrames => _frames.Count;

    /// <summary>累计由 FEC 还原的分片数。</summary>
    public long FecRecoveredFragments => _fecRecovered;

    /// <summary>累计因超时/挤出而丢弃的帧数。</summary>
    public long DroppedFrames => _dropped;

    /// <summary>magic/version/长度不符或字段越界被静默丢弃的数据报数。</summary>
    public long InvalidDatagrams => _invalid;

    /// <summary>
    /// 送入一个数据报。若这一包凑齐了某帧，返回该帧（调用方负责 Dispose）；否则返回 null。
    /// </summary>
    public ReassembledFrame? Add(ReadOnlySpan<byte> datagram)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameReassembler));

        if (!MediaHeader.TryParse(datagram, out var h))
        {
            _invalid++;
            return null;
        }
        if (h.Type != ProtocolConstants.TYPE_VIDEO && h.Type != ProtocolConstants.TYPE_FEC)
        {
            _invalid++;
            return null;
        }
        if (h.FragCnt == 0 || h.FragIdx >= h.FragCnt
            || (datagram.Length <= MediaHeader.Size && h.Type == ProtocolConstants.TYPE_VIDEO))
        {
            _invalid++;
            return null;
        }

        uint fid = h.FrameId;
        if (_closed.Contains(fid)) return null; // 帧已结束，迟到的重复/修复片直接丢弃

        Sweep();

        if (!_frames.TryGetValue(fid, out var s))
        {
            while (_frames.Count >= MaxPendingFrames)
            {
                if (_order.Count == 0) break;
                uint old = _order.Dequeue();
                if (_frames.TryGetValue(old, out var oldState))
                {
                    Release(oldState);
                    MarkClosed(old);
                    _dropped++;
                }
            }
            s = CreateState(h);
            _frames[fid] = s;
            _order.Enqueue(fid);
        }

        var payload = datagram[MediaHeader.Size..];

        if (h.Type == ProtocolConstants.TYPE_FEC)
        {
            s.Repairs[h.FragIdx] ??= RentCopy(payload);
            s.RepairLengths[h.FragIdx] = payload.Length;
            UpdateBlockSize(s, h.FragIdx);
            if (TryRecoverBlock(s, h.FragIdx) && s.HaveCount == s.FragCnt) return Complete(s);
            return null;
        }

        if (s.Have[h.FragIdx]) return null; // 重复包

        s.Payloads[h.FragIdx] = RentCopy(payload);
        s.Lengths[h.FragIdx] = payload.Length;
        s.Have[h.FragIdx] = true;
        s.HaveCount++;
        if (s.HaveCount == s.FragCnt) return Complete(s);

        int blockStart = (h.FragIdx / s.BlockSize) * s.BlockSize;
        if (TryRecoverBlock(s, blockStart) && s.HaveCount == s.FragCnt) return Complete(s);
        return null;
    }

    /// <summary>该帧尚未收到的数据分片下标（升序）。帧不存在则返回空。</summary>
    public IReadOnlyList<ushort> GetMissing(uint frameId)
    {
        if (!_frames.TryGetValue(frameId, out var s)) return Array.Empty<ushort>();
        var list = new List<ushort>();
        for (int i = 0; i < s.FragCnt; i++)
            if (!s.Have[i]) list.Add((ushort)i);
        return list;
    }

    /// <summary>本帧已由 FEC 还原的分片数（帧完成后自动变为 0，完成时请看 ReassembledFrame.FecRecovered）。</summary>
    public int GetFecRecovered(uint frameId) => _frames.TryGetValue(frameId, out var s) ? s.FecRecovered : 0;

    public bool IsPending(uint frameId) => _frames.ContainsKey(frameId);

    /// <summary>主动放弃一帧（例如已发 NACK 仍补不齐）。</summary>
    public bool DropFrame(uint frameId)
    {
        if (!_frames.TryGetValue(frameId, out var s)) return false;
        Release(s);
        MarkClosed(frameId);
        _dropped++;
        return true;
    }

    /// <summary>淘汰超时帧，返回本次淘汰的数量。</summary>
    public int Sweep()
    {
        long now = Environment.TickCount64;
        int dropped = 0;
        while (_order.Count > 0)
        {
            uint id = _order.Peek();
            if (!_frames.TryGetValue(id, out var s))
            {
                _order.Dequeue();
                continue;
            }
            if (now - s.FirstAtMs <= FrameTimeoutMs) break;
            _order.Dequeue();
            Release(s);
            MarkClosed(id);
            _dropped++;
            dropped++;
        }
        return dropped;
    }

    private State CreateState(in MediaHeader h)
    {
        int n = h.FragCnt;
        return new State
        {
            FrameId = h.FrameId,
            FragCnt = h.FragCnt,
            Codec = h.Codec,
            IsKey = h.IsKeyFrame,
            TsMs = h.TsMs,
            FirstAtMs = Environment.TickCount64,
            Payloads = new byte[]?[n],
            Lengths = new int[n],
            Have = new bool[n],
            Repairs = new byte[]?[n],
            RepairLengths = new int[n],
            BlockSize = Math.Min(FecBlockSize, Math.Max(2, n)),
        };
    }

    private static void UpdateBlockSize(State s, int repairIdx)
    {
        if (s.FirstRepairIdx < 0)
        {
            s.FirstRepairIdx = repairIdx;
            return;
        }
        int diff = Math.Abs(repairIdx - s.FirstRepairIdx);
        if (diff > 0 && diff < s.BlockSize) s.BlockSize = diff;
    }

    /// <summary>若该块只缺 1 片且有修复片，则还原。返回是否发生了还原。</summary>
    private bool TryRecoverBlock(State s, int blockStart)
    {
        var repair = s.Repairs[blockStart];
        if (repair is null) return false;

        int end = Math.Min(blockStart + s.BlockSize, s.FragCnt);
        int missing = -1;
        int missingCount = 0;
        for (int i = blockStart; i < end; i++)
        {
            if (!s.Have[i])
            {
                missing = i;
                missingCount++;
            }
        }

        if (missingCount == 0)
        {
            _pool.Return(repair);
            s.Repairs[blockStart] = null;
            return false;
        }
        if (missingCount != 1) return false;

        int len = s.RepairLengths[blockStart];
        var buf = _pool.Rent(Math.Max(len, 1));
        repair.AsSpan(0, len).CopyTo(buf);

        for (int i = blockStart; i < end; i++)
        {
            if (i == missing) continue;
            var src = s.Payloads[i];
            if (src is null) continue;
            int n = Math.Min(s.Lengths[i], len);
            for (int j = 0; j < n; j++) buf[j] ^= src[j];
        }

        // 修复片按块内最长片对齐；丢的是帧尾短片时裁掉补的 0
        if (missing == s.FragCnt - 1)
            while (len > 1 && buf[len - 1] == 0) len--;

        _pool.Return(repair);
        s.Repairs[blockStart] = null;
        s.Payloads[missing] = buf;
        s.Lengths[missing] = len;
        s.Have[missing] = true;
        s.HaveCount++;
        s.FecRecovered++;
        _fecRecovered++;
        return true;
    }

    private ReassembledFrame Complete(State s)
    {
        int total = 0;
        for (int i = 0; i < s.FragCnt; i++) total += s.Lengths[i];

        var buf = _pool.Rent(Math.Max(total, 1));
        int off = 0;
        for (int i = 0; i < s.FragCnt; i++)
        {
            var p = s.Payloads[i];
            int n = s.Lengths[i];
            if (p is not null && n > 0)
            {
                Buffer.BlockCopy(p, 0, buf, off, n);
                off += n;
            }
        }

        var frame = new ReassembledFrame(_pool, s.FrameId, s.IsKey, s.Codec, s.TsMs, total, buf, s.FecRecovered);
        Release(s);
        MarkClosed(s.FrameId);
        return frame;
    }

    private void MarkClosed(uint frameId)
    {
        if (!_closed.Add(frameId)) return;
        _closedOrder.Enqueue(frameId);
        while (_closedOrder.Count > ClosedHistory) _closed.Remove(_closedOrder.Dequeue());
    }

    private byte[] RentCopy(ReadOnlySpan<byte> payload)
    {
        var buf = _pool.Rent(Math.Max(payload.Length, 1));
        payload.CopyTo(buf);
        return buf;
    }

    private void Release(State s)
    {
        _frames.Remove(s.FrameId);
        for (int i = 0; i < s.Payloads.Length; i++)
        {
            var p = s.Payloads[i];
            if (p is not null)
            {
                _pool.Return(p);
                s.Payloads[i] = null;
            }
            var r = s.Repairs[i];
            if (r is not null)
            {
                _pool.Return(r);
                s.Repairs[i] = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var s in _frames.Values) Release(s);
        _frames.Clear();
        _order.Clear();
        _closed.Clear();
        _closedOrder.Clear();
    }
}
