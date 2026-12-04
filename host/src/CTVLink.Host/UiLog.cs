using System.IO;

namespace CTVLink.Host;

/// <summary>极简文件日志，只为无界面联动/自动化排查（WinExe 没有控制台）。</summary>
internal static class UiLog
{
    private static readonly object Gate = new();

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(
                    Path.Combine(Environment.CurrentDirectory, "ui-auto.log"),
                    $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
