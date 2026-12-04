using System.Buffers;
using CTVLink.Protocol;

namespace CTVLink.Core.Media;

/// <summary>
/// 已发视频分片的重传缓存。环形覆盖约 1 秒的发送历史
/// （4K30 / 20Mbps ≈ 2.5MB），超出时间窗或容量后自动淘汰并归还池化缓冲。
///
/// 只缓存 type=VIDEO 的数据片：FEC 修复片的 frag_idx 与块首数据片相同，混存会撞键，
/// 而重传修复片本身没有意义（重传数据片更直接）。
/// </summary>
public sealed class NackCache : IDisposable
{
    private sealed class Entry
    {
        public uint FrameId;
        public ushort FragIdx;
        public long AtMs;
        public byte[]? Buffer;
        public int Length;
    }

    private readonly Entry?[] _slots;
    private readonly Dictionary<ulong, int> _index;
    private readonly ArrayPool<byte> _pool;
    private int _head;
    private int _count;
    private bool _disposed;

    public NackCache(int capacity = 4096, int windowMs = 1000, ArrayPool<byte>? pool = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new Entry?[capacity];
        _index = new Dictionary<ulong, int>(capacity);
        _pool = pool ?? ArrayPool<byte>.Shared;
        WindowMs = Math.Max(1, windowMs);
    }

    /// <summary>超过该时长的条目不再可重传。</summary>
    public int WindowMs { get; set; }

    public int Count => _count;


    /// <summary>缓存一个已发出的数据报（完整 28B 包头 + 负载）。非视频包直接忽略。</summary>
    public bool Add(ReadOnlySpan<byte> datagram)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NackCache));
        if (!MediaHeader.TryParse(datagram, out var h)) return false;
        if (h.Type != ProtocolConstants.TYPE_VIDEO) return false;

        long now = Environment.TickCount64;
        EvictExpired(now);
        while (_count == _slots.Length) EvictOldest();

        int slot = (_head + _count) % _slots.Length;
        var e = _slots[slot] ?? new Entry();

        var buf = _pool.Rent(Math.Max(datagram.Length, 1));
        datagram.CopyTo(buf);
        e.FrameId = h.FrameId;
        e.FragIdx = h.FragIdx;
        e.AtMs = now;
        e.Buffer = buf;
        e.Length = datagram.Length;

        _slots[slot] = e;
        _index[Key(h.FrameId, h.FragIdx)] = slot;
        _count++;
        return true;
    }

    /// <summary>按 (frame_id, frag_idx) 取回原始数据报，供 NACK 重传。</summary>
    public bool TryGet(uint frameId, ushort fragIdx, out ReadOnlyMemory<byte> datagram)
    {
        if (!_disposed && _index.TryGetValue(Key(frameId, fragIdx), out int slot))
        {
            var e = _slots[slot];
            if (e is not null && e.Buffer is not null && e.FrameId == frameId && e.FragIdx == fragIdx
                && Environment.TickCount64 - e.AtMs <= WindowMs)
            {
                datagram = e.Buffer.AsMemory(0, e.Length);
                return true;
            }
        }
        datagram = default;
        return false;
    }

    private static ulong Key(uint frameId, ushort fragIdx) => ((ulong)frameId << 16) | fragIdx;

    private void EvictExpired(long now)
    {
        while (_count > 0)
        {
            var e = _slots[_head];
            if (e is null || now - e.AtMs <= WindowMs) break;
            EvictOldest();
        }
    }

    private void EvictOldest()
    {
        var e = _slots[_head];
        if (e is not null)
        {
            _index.Remove(Key(e.FrameId, e.FragIdx));
            if (e.Buffer is not null)
            {
                _pool.Return(e.Buffer);
                e.Buffer = null;
            }
            e.Length = 0;
            e.FrameId = 0;
            e.FragIdx = 0;
            _slots[_head] = null;
        }
        _head = (_head + 1) % _slots.Length;
        _count--;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _slots.Length; i++)
        {
            var e = _slots[i];
            if (e?.Buffer is not null)
            {
                _pool.Return(e.Buffer);
                e.Buffer = null;
            }
            _slots[i] = null;
        }
        _index.Clear();
        _count = 0;
    }
}
