using System.Windows;

namespace CTVLink.Host;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            // 无人值守自检：不开窗口，直接跑 发现→配对→开流，结束后退出。
            // WinExe 没有控制台，结果写文件 + 退出码，便于 CI / 手工验证。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var ip = e.Args.FirstOrDefault(a => a.StartsWith("--ip=", StringComparison.OrdinalIgnoreCase))?[5..]
                     ?? "127.0.0.1";
            var seconds = 8;
            var secArg = e.Args.FirstOrDefault(a => a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase));
            // 上限放宽到 3600s：长时稳定性/色彩验收需要连续跑 20 分钟以上。
            // （原先上限 120s，是早期联调时防手滑写的，对验收场景不够用）
            if (secArg is not null && int.TryParse(secArg[10..], out var s)) seconds = Math.Clamp(s, 3, 3600);

            var pin = e.Args.FirstOrDefault(a => a.StartsWith("--pin=", StringComparison.OrdinalIgnoreCase))?[6..] ?? "123456";
            var scaleArg = e.Args.FirstOrDefault(a => a.StartsWith("--scale=", StringComparison.OrdinalIgnoreCase));
            var scaleMode = scaleArg is not null && int.TryParse(scaleArg[8..], out var sm) ? sm : 1;
            var brArg = e.Args.FirstOrDefault(a => a.StartsWith("--bitrate=", StringComparison.OrdinalIgnoreCase));
            var bitrateKbps = brArg is not null && int.TryParse(brArg[10..], out var bk) ? bk : 0;
            _ = Task.Run(() => SelfTest.RunAsync(ip, seconds, pin, code => Dispatcher.InvokeAsync(() => Shutdown(code)), scaleMode, bitrateKbps));
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        // 联调开关：--auto-cast 在 4s 后自动触发一次投屏，--exit-after=N 秒后退出。
        if (e.Args.Any(a => a.Equals("--auto-cast", StringComparison.OrdinalIgnoreCase)))
        {
            var tries = 0;
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            t.Tick += (_, _) =>
            {
                tries++;
                if (window.TryAutoCast() || tries >= 15) t.Stop();
            };
            t.Start();

            var exitArg = e.Args.FirstOrDefault(a => a.StartsWith("--exit-after=", StringComparison.OrdinalIgnoreCase));
            if (exitArg is not null && int.TryParse(exitArg[13..], out var after) && after > 0)
            {
                var q = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(after) };
                q.Tick += (_, _) => { q.Stop(); Shutdown(0); };
                q.Start();
            }
        }
    }
}
