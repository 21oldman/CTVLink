using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace CTVLink.Host.Services;

/// <summary>
/// 枚举可供投屏的顶层窗口。
///
/// 为什么需要它：WGC 的 GraphicsCaptureItem 支持窗口级捕获（CreateForWindow），
/// 用户只想投某个播放器/PPT 时，整屏投屏会把桌面其他内容也带出去。
/// 这里筛出"有标题、可见、非最小化、非系统壳窗口"的顶层窗口供选择。
/// </summary>
public static class WindowEnumerator
{
    public sealed record WindowInfo(IntPtr Handle, string Title, string Process);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    /// <summary>DWMWA_CLOAKED：UWP 应用隐藏窗口会返回非 0，需要排除。</summary>
    private const int DWMWA_CLOAKED = 14;

    /// <summary>窗口自身占据的屏幕区域（排除阴影边框）。</summary>

    public static List<WindowInfo> Enumerate()
    {
        var result = new List<WindowInfo>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (IsIconic(hWnd)) return true;

            // 被 DWM 遮蔽的窗口（UWP 后台页、部分虚拟桌面窗口）不可见但 IsWindowVisible 为真
            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            int len = GetWindowTextLengthW(hWnd);
            if (len <= 0) return true;


            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            if (title.Length == 0) return true;

            // 排除桌面本身和任务栏这类系统壳窗口
            if (title is "Program Manager" or "Windows Input Experience") return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            string proc = "";
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                proc = p.ProcessName;
            }
            catch { /* 权限不足或进程已退出，忽略 */ }

            result.Add(new WindowInfo(hWnd, title, proc));
            return true;
        }, IntPtr.Zero);

        return result;
    }
}
