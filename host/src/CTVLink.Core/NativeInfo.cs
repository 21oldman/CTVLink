using System.Runtime.InteropServices;
using CTVLink.Core.Interop;

namespace CTVLink.Core;

/// <summary>原生层版本与自检信息。</summary>
public static class NativeInfo
{
    public static string AbiVersion
    {
        get
        {
            try
            {
                var v = NativeMethods.ctv_abi_version();
                return $"0x{v:X8}";
            }
            catch (DllNotFoundException)
            {
                return "CTVEncode.dll 未找到";
            }
            catch (EntryPointNotFoundException)
            {
                return "导出函数不匹配";
            }
        }
    }

    public static long ClockNowMs()
    {
        try { return NativeMethods.ctv_clock_now_ms(); }
        catch { return -1; }
    }

    /// <summary>诊断报告，供 UI 与日志使用。</summary>
    public static string Diagnose()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"ABI: {AbiVersion}");
        sb.AppendLine($"DLL 路径: {DllPath()}");

        var encoders = NativeEncoder.Enumerate();
        sb.AppendLine($"编码器: {encoders.Count} 个");
        foreach (var (name, codec, isHw, maxW, maxH) in encoders)
        {
            sb.AppendLine($"  - {name}  {codec}  {(isHw ? "硬件" : "软件")}  最大 {maxW}x{maxH}");
        }

        var audio = NativeAudio.TryCreate(5, out var err);
        if (audio is null)
            sb.AppendLine($"音频: 不可用（{err}）");
        else
        {
            sb.AppendLine($"音频: 可用，采集水位 {audio.LatencyMs}ms");
            audio.Dispose();
        }
        return sb.ToString();
    }

    private static string DllPath()
    {
        try
        {
            return System.IO.Path.Combine(AppContext.BaseDirectory, "CTVEncode.dll");
        }
        catch
        {
            return "?";
        }
    }
}
