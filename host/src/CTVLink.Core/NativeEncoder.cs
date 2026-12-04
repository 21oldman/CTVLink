using System.Runtime.InteropServices;
using CTVLink.Core.Interop;

namespace CTVLink.Core;

/// <summary>IEncoderApi 的原生实现。整个 Core 里唯一接触 CTVEncode.dll 的地方。</summary>
public sealed class NativeEncoder : IEncoderApi
{
    private readonly IntPtr _handle;
    private bool _disposed;

    public string Name { get; }
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }

    private NativeEncoder(IntPtr handle, string name)
    {
        _handle = handle;
        Name = name;
    }

    public static NativeEncoder? TryCreate(EncoderConfig cfg, out string error)
    {
        var native = new CtvEncConfig
        {
            struct_size = (uint)Marshal.SizeOf<CtvEncConfig>(),
            adapter_index = cfg.AdapterIndex,
            output_index = cfg.OutputIndex,
            width = cfg.Width,
            height = cfg.Height,
            fps = cfg.Fps,
            codec = (int)cfg.Codec,
            bitrate_kbps = cfg.BitrateKbps,
            quality = cfg.Quality,
            gop = cfg.Gop,
            slices = cfg.Slices,
            keep_aspect = cfg.ScaleMode,
            encoder_name = EncodeName(cfg.EncoderName),
            capture_backend = cfg.CaptureBackend,
            window_handle = cfg.WindowHandle,
        };

        var errBuf = new byte[512];
        IntPtr h;
        try
        {
            h = NativeMethods.ctv_enc_create(ref native, errBuf, errBuf.Length);
        }
        catch (DllNotFoundException e)
        {
            error = $"CTVEncode.dll 未找到：{e.Message}";
            return null;
        }
        catch (EntryPointNotFoundException e)
        {
            error = $"CTVEncode.dll 版本不匹配：{e.Message}";
            return null;
        }

        if (h == IntPtr.Zero)
        {
            error = ReadErr(errBuf);
            return null;
        }

        error = "";
        var enc = new NativeEncoder(h, string.IsNullOrEmpty(cfg.EncoderName) ? "auto" : cfg.EncoderName);

        // 立刻抓一次以确定源尺寸（失败不影响创建）
        if (enc.Capture(100) == CaptureResult.Ok) { /* 尺寸已回填 */ }
        if (enc.SourceWidth == 0)
        {
            enc.SourceWidth = cfg.Width;
            enc.SourceHeight = cfg.Height;
        }
        return enc;
    }

    /// <summary>枚举本机可用编码器。</summary>
    public static IReadOnlyList<(string Name, VideoCodec Codec, bool IsHw, int MaxW, int MaxH)> Enumerate()
    {
        var result = new List<(string, VideoCodec, bool, int, int)>();
        int total;
        try
        {
            total = NativeMethods.ctv_enc_enumerate(IntPtr.Zero, 0);
        }
        catch (DllNotFoundException)
        {
            return result;
        }

        if (total <= 0) return result;

        var size = Marshal.SizeOf<CtvEncInfo>();
        var buf = Marshal.AllocHGlobal(size * total);
        try
        {
            var got = NativeMethods.ctv_enc_enumerate(buf, total);
            for (var i = 0; i < Math.Min(got, total); i++)
            {
                var info = Marshal.PtrToStructure<CtvEncInfo>(buf + i * size);
                var name = DecodeName(info.name);
                result.Add((name, (VideoCodec)info.codec, info.is_hw != 0, info.max_w, info.max_h));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return result;
    }

    public CaptureResult Capture(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var r = NativeMethods.ctv_enc_capture(_handle, timeoutMs);
        if (r > 0)
        {
            // 源尺寸在 reset/分辨率变化后需要刷新，这里靠 Stats 无法取到，
            // 由原生层在 capture 时内部维护，C ABI 暂不暴露；用配置值兜底。
            return CaptureResult.Ok;
        }
        return r == 0 ? CaptureResult.NoChange : CaptureResult.Lost;
    }

    public bool Encode()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NativeMethods.ctv_enc_encode(_handle) > 0;
    }

    public EncodedFrame? Read()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pkt = new CtvPacket { struct_size = (uint)Marshal.SizeOf<CtvPacket>() };
        if (NativeMethods.ctv_enc_read(_handle, ref pkt) <= 0 || pkt.size <= 0) return null;

        var frame = EncodedFrame.Rent(pkt.size, pkt.pts_ms, pkt.is_key != 0, pkt.enc_ms);
        Marshal.Copy(pkt.data, frame.Buffer, 0, pkt.size);
        return frame;
    }

    public bool Reconfigure(EncoderConfig cfg)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var native = new CtvEncConfig
        {
            struct_size = (uint)Marshal.SizeOf<CtvEncConfig>(),
            adapter_index = cfg.AdapterIndex,
            output_index = cfg.OutputIndex,
            width = cfg.Width,
            height = cfg.Height,
            fps = cfg.Fps,
            codec = (int)cfg.Codec,
            bitrate_kbps = cfg.BitrateKbps,
            quality = cfg.Quality,
            gop = cfg.Gop,
            slices = cfg.Slices,
            keep_aspect = cfg.ScaleMode,
            encoder_name = EncodeName(cfg.EncoderName),
            capture_backend = cfg.CaptureBackend,
            window_handle = cfg.WindowHandle,
        };
        return NativeMethods.ctv_enc_reconfigure(_handle, ref native) == 0;
    }

    public void ForceKeyframe()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.ctv_enc_force_keyframe(_handle);
    }

    public bool ResetCapture(out int width, out int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var w = 0;
        var h = 0;
        var ok = NativeMethods.ctv_enc_reset_capture(_handle, ref w, ref h) == 0;
        width = w;
        height = h;
        if (ok && w > 0)
        {
            SourceWidth = w;
            SourceHeight = h;
        }
        return ok;
    }

    public long Stat(EncoderStat which) => NativeMethods.ctv_enc_stats(_handle, (int)which);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeMethods.ctv_enc_destroy(_handle);
    }

    private static byte[] EncodeName(string name)
    {
        var buf = new byte[32];
        if (string.IsNullOrEmpty(name)) return buf;
        var bytes = System.Text.Encoding.ASCII.GetBytes(name);
        Array.Copy(bytes, buf, Math.Min(bytes.Length, 31));
        return buf;
    }

    private static string DecodeName(byte[]? raw)
    {
        if (raw is null) return "";
        var len = Array.IndexOf(raw, (byte)0);
        if (len < 0) len = raw.Length;
        return System.Text.Encoding.ASCII.GetString(raw, 0, len);
    }

    private static string ReadErr(byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return System.Text.Encoding.UTF8.GetString(buf, 0, len);
    }
}
