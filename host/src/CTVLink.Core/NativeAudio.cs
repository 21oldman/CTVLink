using System.Runtime.InteropServices;
using CTVLink.Core.Interop;

namespace CTVLink.Core;

/// <summary>IAudioApi 的原生实现（WASAPI Loopback）。</summary>
public sealed class NativeAudio : IAudioApi
{
    private readonly IntPtr _handle;
    private bool _disposed;

    private NativeAudio(IntPtr handle) => _handle = handle;

    public static NativeAudio? TryCreate(int packetMs, out string error)
    {
        var cfg = new CtvAudioConfig
        {
            struct_size = (uint)Marshal.SizeOf<CtvAudioConfig>(),
            sample_rate = Protocol.ProtocolConstants.AUDIO_RATE,
            channels = Protocol.ProtocolConstants.AUDIO_CH,
            bits = Protocol.ProtocolConstants.AUDIO_BITS,
            packet_ms = packetMs,
        };

        var errBuf = new byte[512];
        IntPtr h;
        try
        {
            h = NativeMethods.ctv_audio_create(ref cfg, errBuf, errBuf.Length);
        }
        catch (DllNotFoundException e)
        {
            error = $"CTVEncode.dll 未找到：{e.Message}";
            return null;
        }

        if (h == IntPtr.Zero)
        {
            error = ReadErr(errBuf);
            return null;
        }

        error = "";
        return new NativeAudio(h);
    }

    public AudioFrame? Read(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var blk = new CtvAudioBlock { struct_size = (uint)Marshal.SizeOf<CtvAudioBlock>() };
        var r = NativeMethods.ctv_audio_read(_handle, ref blk, timeoutMs);
        if (r <= 0 || blk.size <= 0) return null;

        var frame = AudioFrame.Rent(blk.size, blk.sample_offset, blk.ts_ms);
        Marshal.Copy(blk.data, frame.Buffer, 0, blk.size);
        return frame;
    }

    public bool Restart()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NativeMethods.ctv_audio_restart(_handle) == 0;
    }

    public int LatencyMs => NativeMethods.ctv_audio_latency_ms(_handle);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeMethods.ctv_audio_destroy(_handle);
    }

    private static string ReadErr(byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return System.Text.Encoding.UTF8.GetString(buf, 0, len);
    }
}
