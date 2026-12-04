using System.Net;
using System.Net.Sockets;

namespace CTVLink.Core.Media;

/// <summary>
/// 生产用 UDP 媒体出口。两个 Windows 特有坑必须处理，否则 4K 关键帧突发会在
/// 协议栈里静默丢包、或对端不在时 SendTo 抛 ConnectionReset：
///
/// 1. SO_SNDBUF 默认约 64KB，一帧 300 片（≈400KB）连续 Send 会把发送队列打爆 ——
///    抬到 4MB（Windows 内部会再翻倍）。
/// 2. 关闭 SIO_UDP_CONNRESET：ICMP port unreachable 会让后续 send 抛
///    SocketException(10054)。本类吞掉单次发送错误并计数，不打断整帧。
/// </summary>
public sealed class UdpMediaSink : IDatagramSink, IDisposable
{
    /// <summary>SIO_UDP_CONNRESET = 0x9800000C，Windows 专用 ioctl。</summary>
    private const long SioUdpConnReset = 0x9800000C;

    private readonly Socket _socket;
    private long _bytes;
    private long _datagrams;
    private long _errors;
    private bool _disposed;

    public UdpMediaSink(IPEndPoint target, int sendBufferBytes = 4 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(target);
        _socket = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendBuffer, sendBufferBytes);
        }
        catch (SocketException)
        {
            // 系统拒绝更大的缓冲时退回默认值，不影响功能
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                _socket.IOControl((IOControlCode)SioUdpConnReset, new byte[4], null);
            }
            catch (SocketException)
            {
                // 老系统 / 受限环境不支持该 ioctl，发送错误由计数器兜底
            }
        }

        _socket.Connect(target);
    }

    /// <summary>已成功交给协议栈的字节数。</summary>
    public long BytesSent => Interlocked.Read(ref _bytes);

    public long DatagramsSent => Interlocked.Read(ref _datagrams);

    /// <summary>发送失败次数（含 ConnectionReset / 缓冲满导致的 WouldBlock）。</summary>
    public long SendErrors => Interlocked.Read(ref _errors);

    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(UdpMediaSink));
        try
        {
            int n = _socket.Send(datagram);
            Interlocked.Add(ref _bytes, n);
            Interlocked.Increment(ref _datagrams);
        }
        catch (SocketException)
        {
            Interlocked.Increment(ref _errors);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
    }
}
