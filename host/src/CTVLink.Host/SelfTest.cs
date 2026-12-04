using System.IO;
using System.Text;
using CTVLink.Core;
using CTVLink.Core.Discovery;
using CTVLink.Core.Session;

namespace CTVLink.Host;

/// <summary>
/// 无界面自检：按真实 Host 的路径跑 发现 → 配对 → 开流 → 收 stats，最后退出。
/// 仅用于本机没有电视时联调（配合 <c>ctvloop tvmock</c>）。
/// WinExe 无控制台，日志写文件。
/// </summary>
internal static class SelfTest
{
    private static readonly object LogLock = new();
    private static readonly StringBuilder Buffer = new();

    public static async Task RunAsync(string ip, int seconds, string pin, Action<int> shutdown, int scaleMode = 1, int bitrateKbps = 0)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        string logPath = Path.Combine(Environment.CurrentDirectory, "selftest.log");
        int exit = 1;

        var discovery = new UdpDiscoveryService();
        CastSession? session = null;
        try
        {
            Log($"=== CTVLink selftest {DateTime.Now:yyyy-MM-dd HH:mm:ss} target={ip} ===");
            await discovery.StartAsync().ConfigureAwait(false);
            await discovery.AddManualAsync($"{ip}:47822").ConfigureAwait(false);
            await Task.Delay(2000).ConfigureAwait(false);

            var dev = discovery.Snapshot().FirstOrDefault(d => d.Address == ip)
                      ?? discovery.Snapshot().FirstOrDefault();
            if (dev is null)
            {
                Log("FAIL: 未发现任何设备（确认 tvmock 已启动且 47822 可达）");
                exit = 2;
                return;
            }

            string nonce = discovery.NonceOf(dev.TvId) ?? "";
            Log($"发现设备：{dev.Name} ({dev.Model}) {dev.Address}:{dev.TcpPort} " +
                $"caps={dev.MaxWidth}x{dev.MaxHeight} codecs={string.Join("/", dev.Codecs)} nonce={(nonce.Length > 6 ? nonce[..6] : nonce)}…");

            session = new CastSession();
            session.StateChanged += st => Log($"  state → {st}");
            session.ErrorOccurred += msg => Log($"  error: {msg}");
            session.StatsUpdated += st => Log($"  stats {st.Width}x{st.Height}@{st.Fps} {st.BitrateKbps}kbps " +
                                              $"recv={st.RecvFps:0.0}fps lost={st.LostRate * 100:0.00}% " +
                                              $"rtt={st.RttMs}ms decQ={st.DecQueue} enc={st.EncodeMs:0.0}ms audio={st.AudioEnabled}");

            var opts = new CastOptions
            {
                Width = 0,
                Height = 0,
                Fps = 60,
                BitrateKbps = bitrateKbps,
                AudioEnabled = true,
                ScaleMode = scaleMode,
            };

            await session.StartAsync(dev, nonce, "", opts,
                _ => Task.FromResult<string?>(pin)).ConfigureAwait(false);

            Log($"配对/开流成功，token={(session.SessionToken.Length > 8 ? session.SessionToken[..8] : session.SessionToken)}…");
            Log($"画面适配：{scaleMode switch { 0 => "填满裁剪", 2 => "平铺拉伸", _ => "完整比例" }}");
            Log($"编码配置：{session.ActiveConfig}");
            Log($"开始推流 {seconds}s …");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                var st = session.LastStats;
                if (st is not null)
                    Log($"  [{sw.Elapsed.TotalSeconds:0}s] {st.Width}x{st.Height}@{st.Fps} " +
                        $"{st.BitrateKbps}kbps enc={st.EncodeMs:0.0}ms | diag={session.PipelineDiag}");
            }

            Log("PASS: 流已建立且收到统计");
            exit = 0;
        }
        catch (Exception ex)
        {
            Log($"FAIL: {ex.GetType().Name}: {ex.Message}");
            exit = 3;
        }
        finally
        {
            try { if (session is not null) await session.StopAsync("selftest").ConfigureAwait(false); } catch { }
            try { if (session is not null) await session.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await discovery.DisposeAsync().ConfigureAwait(false); } catch { }

            Log($"=== 结束 exit={exit} ===");
            try { File.WriteAllText(logPath, Buffer.ToString(), new UTF8Encoding(false)); } catch { }
            shutdown(exit);
        }
    }

    private static void Log(string line)
    {
        lock (LogLock)
        {
            Buffer.AppendLine(line);
            try { Console.WriteLine(line); } catch { }
            // 实时落盘：进程被强杀（卡死后只能 taskkill）时 finally 不会执行，
            // 只靠退出时统一写文件会把最关键的现场信息全部丢掉。
            try
            {
                File.AppendAllText(
                    Path.Combine(Environment.CurrentDirectory, "selftest.log"),
                    line + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
