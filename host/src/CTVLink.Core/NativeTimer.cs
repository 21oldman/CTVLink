using System.Runtime.InteropServices;

namespace CTVLink.Core;

/// <summary>
/// 高精度等待定时器（1ms 以内）。
/// 绝不能用 Thread.Sleep(5) —— Windows 默认时钟精度 15.6ms，音频会被拖成周期性断流。
/// </summary>
public sealed class NativeTimer : IDisposable
{
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    private IntPtr _handle;

    public NativeTimer()
    {
        _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        IsHighResolution = _handle != IntPtr.Zero;
        if (_handle == IntPtr.Zero)
        {
            // 回退到普通可等待定时器（精度差一些但可用）
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
        }
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWaitableTimerEx 失败: {Marshal.GetLastWin32Error()}");
    }

    public bool IsHighResolution { get; }

    /// <summary>等待到指定绝对时刻（Stopwatch 时间轴，毫秒）。</summary>
    public void WaitUntil(long dueMs)
    {
        var now = Environment.TickCount64;
        var delta = dueMs - now;
        if (delta <= 0) return;

        // 相对时间用 100ns 单位，负数表示相对
        var due = -delta * 10_000L;
        if (!SetWaitableTimer(_handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) return;
        WaitForSingleObject(_handle, (uint)(delta + 50));
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        CloseHandle(_handle);
        _handle = IntPtr.Zero;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr h, ref long dueTime, int period,
        IntPtr completionRoutine, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr h, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);
}
