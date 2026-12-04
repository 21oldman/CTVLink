using System.Runtime.InteropServices;

namespace CTVLink.Core.Interop;

/// <summary>
/// CTVEncode.dll 的 P/Invoke 声明。17 个导出，全部 __cdecl。
/// 保持与 host/native/include/CTVEncode.h 一一对应，任何一侧新增函数都要同步。
/// </summary>
internal static class NativeMethods
{
    internal const string Dll = "CTVEncode";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint ctv_abi_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern long ctv_clock_now_ms();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_enumerate(IntPtr arr, int cap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ctv_enc_create(ref CtvEncConfig cfg, byte[] err, int errcap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_capture(IntPtr enc, int timeoutMs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_encode(IntPtr enc);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_read(IntPtr enc, ref CtvPacket pkt);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_reconfigure(IntPtr enc, ref CtvEncConfig cfg);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_force_keyframe(IntPtr enc);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_enc_reset_capture(IntPtr enc, ref int w, ref int h);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern long ctv_enc_stats(IntPtr enc, int which);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ctv_enc_destroy(IntPtr enc);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr ctv_audio_create(ref CtvAudioConfig cfg, byte[] err, int errcap);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_audio_read(IntPtr aud, ref CtvAudioBlock blk, int timeoutMs);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_audio_restart(IntPtr aud);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int ctv_audio_latency_ms(IntPtr aud);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void ctv_audio_destroy(IntPtr aud);
}

[StructLayout(LayoutKind.Sequential)]
internal struct CtvEncConfig
{
    public uint struct_size;
    public int adapter_index;
    public uint output_index;
    public int width;
    public int height;
    public int fps;
    public int codec;
    public int bitrate_kbps;
    public int quality;
    public int gop;
    public int slices;
    public int keep_aspect;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
    public byte[] encoder_name;

    /* v2 追加：旧版原生 DLL 不读这些字段，但结构体大小已由 struct_size 告知，
     * 所以只要 struct_size 传对，两边可以各自兼容。 */
    public int capture_backend;   /* 0=auto 1=wgc 2=dxgi 3=gdi */
    public long window_handle;    /* 0=整屏，否则 HWND（仅 WGC） */
}

[StructLayout(LayoutKind.Sequential)]
internal struct CtvEncInfo
{
    public uint struct_size;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
    public byte[] name;
    public int codec;
    public int is_hw;
    public int max_w;
    public int max_h;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CtvPacket
{
    public uint struct_size;
    public uint flags;
    public IntPtr data;
    public int size;
    public int is_key;
    public long pts_ms;
    public int enc_ms;
    public int reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CtvAudioConfig
{
    public uint struct_size;
    public int sample_rate;
    public int channels;
    public int bits;
    public int packet_ms;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CtvAudioBlock
{
    public uint struct_size;
    public uint flags;
    public IntPtr data;
    public int size;
    public uint sample_offset;
    public long ts_ms;
}
