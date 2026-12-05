using System.Windows;
using System.Windows.Threading;
using CTVLink.Host.ViewModels;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace CTVLink.Host;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private Forms.NotifyIcon? _tray;
    private bool _exitRequested;
    private bool _balloonShown;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        Loaded += async (_, _) =>
        {
            // 先重连一次选中项绑定：构造期的通知早于绑定建立，
            // 会让分辨率/帧率/编码器三个下拉框显示为空白。
            _vm.RefreshSelectionBindings();
            await _vm.InitializeAsync();
        };
        StateChanged += OnWindowStateChanged;
        Closing += OnClosing;

        CreateTrayIcon();
    }

    /// <summary>自动化联调：选中第一个在线设备并走与点击"投屏"完全相同的命令路径。</summary>
    internal bool TryAutoCast()
    {
        _vm.AutoPin = "123456";
        // 联调时优先选 tvmock，避免误连局域网里真实电视
        var dev = _vm.Devices.FirstOrDefault(d => d.IsOnline && d.Name.Contains("tvmock", StringComparison.OrdinalIgnoreCase))
                  ?? _vm.Devices.FirstOrDefault(d => d.IsOnline)
                  ?? _vm.Devices.FirstOrDefault();
        UiLog.Write($"auto-cast: devices={_vm.Devices.Count} selected={dev?.Name ?? "<none>"}");
        if (dev is null) return false;

        _vm.SelectedDevice = dev;
        if (!_vm.CastCommand.CanExecute(null))
        {
            UiLog.Write("auto-cast: CastCommand 不可执行");
            return false;
        }
        UiLog.Write("auto-cast: 触发投屏命令");
        _vm.CastCommand.Execute(null);
        return true;
    }

    // ── 托盘 ──────────────────────────────────────────────────────────

    private void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var showItem = new Forms.ToolStripMenuItem("显示主窗口");
        showItem.Click += (_, _) => RestoreFromTray();

        var stopItem = new Forms.ToolStripMenuItem("停止投屏");
        stopItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            if (_vm.StopCommand.CanExecute(null)) _vm.StopCommand.Execute(null);
        });

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => ExitApp();

        menu.Items.Add(showItem);
        menu.Items.Add(stopItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "视连 CTVLink",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
    }

    /* 托盘图标用程序自己的 logo，不要用系统默认的"应用程序"图标。
     *
     * app.ico 里含 16/32/48/64/128/256 六种尺寸，
     * 按系统推荐的托盘尺寸取（高 DPI 下是 20/24，不是固定 16），
     * 让 Windows 从 ico 里挑最匹配的那一帧，避免缩放发糊。 */
    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            string path = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (System.IO.File.Exists(path))
            {
                var size = Forms.SystemInformation.SmallIconSize;
                return new Drawing.Icon(path, size);
            }
        }
        catch { }
        return Drawing.SystemIcons.Application;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) return;
        Hide();
        if (_balloonShown || _tray is null) return;
        _balloonShown = true;
        _tray.ShowBalloonTip(2000, "CTVLink 仍在运行", "双击托盘图标可恢复窗口。", Forms.ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        /* 关窗口 ≠ 退出程序，只是收进托盘。
         *
         * 原来这里漏了 e.Cancel = true —— 用户点右上角 X 之后窗口真的销毁了，
         * 而 ShutdownMode=OnExplicitShutdown 下没有窗口的 WPF 进程会跟着结束，
         * 投屏直接断掉。表现就是「莫名其妙 Host 自己退出了」。
         *
         * 真正的退出只有一条路：托盘菜单「退出」→ ExitApp()。 */
        if (!_exitRequested)
        {
            e.Cancel = true;
            Hide();
            UiLog.Write("window: closing -> hidden to tray");
            return;
        }

        UiLog.Write("window: closing (exit requested)");
        ShutdownTray();
        try { _vm.Shutdown(); } catch { }
    }

    private void ExitApp()
    {
        UiLog.Write("app: exit via tray menu");
        _exitRequested = true;
        Dispatcher.Invoke(() =>
        {
            ShutdownTray();
            System.Windows.Application.Current.Shutdown();
        });
    }

    private void ShutdownTray()
    {
        if (_tray is null) return;
        _tray.Visible = false;
        _tray.Dispose();
        _tray = null;
    }
}
