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

            /* 全局异常捕获。
             *
             * 之前 Host 偶尔静默退出，日志停在最后一条 stats，事件日志里也没有
             * WER 记录 —— 说明不是硬崩溃，而是异常被某处吞掉后进程结束。
             * 把三条路径都记下来，下次退出时能直接看到原因。 */
            DispatcherUnhandledException += (_, ex) =>
            {
                UiLog.Write($"UNHANDLED(UI): {ex.Exception.GetType().Name}: {ex.Exception.Message}");
                UiLog.Write(ex.Exception.ToString());
            };
            AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            {
                UiLog.Write($"UNHANDLED(DOMAIN) terminating={ex.IsTerminating}: {ex.ExceptionObject}");
            };
            TaskScheduler.UnobservedTaskException += (_, ex) =>
            {
                UiLog.Write($"UNHANDLED(TASK): {ex.Exception}");
            };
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

        UiLog.Write("app: startup");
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

    /* 进程退出前最后一条日志。
     * 配合 OnClosing / ExitApp 的日志，能区分「托盘菜单退出」「--exit-after」
     * 和「异常导致退出」三种情况。 */
    protected override void OnExit(ExitEventArgs e)
    {
        UiLog.Write($"app: OnExit code={e.ApplicationExitCode}");
        base.OnExit(e);
    }
}
