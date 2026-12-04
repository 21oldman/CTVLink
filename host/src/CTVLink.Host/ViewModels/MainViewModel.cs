using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Threading;
using CTVLink.Core;
using CTVLink.Core.Discovery;
using CTVLink.Core.Session;
using CTVLink.Host.Models;
using CTVLink.Host.Mvvm;

namespace CTVLink.Host.ViewModels;

public sealed class EncoderItem
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public override string ToString() => Label;
}

/// <summary>
/// 主窗口 ViewModel。所有会话/采集/socket 操作都丢到后台线程，
/// 事件回到 UI 线程后才改属性 —— WPF 绑定只在 UI 线程安全。
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly UdpDiscoveryService _discovery = new();
    private readonly CastSession _session = new();
    private readonly HostSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, DeviceItemViewModel> _deviceIndex = new(StringComparer.Ordinal);

    /// <summary>仅自动化联调用：设置后跳过配对弹窗与音频隐私提示。</summary>
    internal string? AutoPin;

    private TaskCompletionSource<string?>? _pinTcs;
    private TaskCompletionSource<bool>? _privacyTcs;
    private bool _initialized;
    private bool _disposed;

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _settings = HostSettings.Load();

        ResolutionOptions = new ObservableCollection<string> { "自动（按网络与电视能力）", "4K 3840×2160", "1440p 2560×1440", "1080p 1920×1080", "720p 1280×720", "480p 854×480", "360p 640×360" };
        FpsOptions = new ObservableCollection<int> { 30, 60 };
        Encoders = new ObservableCollection<EncoderItem>();

        LoadEncoders();
        ApplySettingsToUi();

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => true);
        AddManualCommand = new RelayCommand(() => _ = AddManualAsync());
        CastCommand = new RelayCommand(() => _ = CastAsync(), CanCast);
        StopCommand = new RelayCommand(() => _ = StopAsync(), () => IsStreaming || IsBusy);
        SaveSettingsCommand = new RelayCommand(() => { PersistSettings(); ErrorText = "设置已保存"; });
        RefreshWindowsCommand = new RelayCommand(RefreshWindows, () => true);
        RefreshWindows();
        ShowDevicesCommand = new RelayCommand(() => { IsDevicesPage = true; IsSettingsPage = false; });
        ShowSettingsCommand = new RelayCommand(() => { IsSettingsPage = true; IsDevicesPage = false; });
        SubmitPinCommand = new RelayCommand(SubmitPin, () => PinVisible && PinInput.Length == 6);
        CancelPinCommand = new RelayCommand(CancelPin);
        AcceptPrivacyCommand = new RelayCommand(AcceptPrivacy);
        CancelPrivacyCommand = new RelayCommand(CancelPrivacy);
        DismissErrorCommand = new RelayCommand(() => ErrorText = "");

        _session.StateChanged += OnSessionStateChanged;
        _session.StatsUpdated += OnSessionStats;
        _session.ErrorOccurred += msg => _dispatcher.InvokeAsync(() => ErrorText = msg);
        _discovery.DevicesChanged += () => _dispatcher.InvokeAsync(RefreshDevices);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            RefreshDevices();
            UpdateStatusFromSession();
        };
        _timer.Start();
    }

    // ── 集合与设置绑定 ────────────────────────────────────────────────
    public ObservableCollection<DeviceItemViewModel> Devices { get; } = new();
    public ObservableCollection<string> ResolutionOptions { get; }

    /* ---- 编码质量 ---- */
    public ObservableCollection<string> EncodeQualityOptions { get; } =
        new() { "速度优先（最省 CPU/GPU）", "平衡", "质量优先（推荐）" };

    public int EncodeQualityIndex
    {
        get => Math.Clamp(_settings.EncodeQuality, 0, 2);
        set
        {
            _settings.EncodeQuality = value;
            OnPropertyChanged();
        }
    }

    /* ---- 采集方式 ---- */
    public ObservableCollection<string> CaptureBackendOptions { get; } =
        new() { "自动（优先 WGC）", "WGC（推荐）", "DXGI", "GDI（兜底）" };

    public int CaptureBackendIndex
    {
        get => _settings.CaptureBackend?.ToLowerInvariant() switch
        {
            "wgc" => 1,
            "dxgi" => 2,
            "gdi" => 3,
            _ => 0,
        };
        set
        {
            _settings.CaptureBackend = value switch
            {
                1 => "wgc",
                2 => "dxgi",
                3 => "gdi",
                _ => "auto",
            };
            OnPropertyChanged();
        }
    }

    /* ---- 投屏内容 ---- */
    public ObservableCollection<string> CaptureTargetOptions { get; } =
        new() { "整个屏幕", "单个窗口（需 WGC）" };

    public int CaptureTargetIndex
    {
        get => _settings.CaptureTarget == "window" ? 1 : 0;
        set
        {
            _settings.CaptureTarget = value == 1 ? "window" : "screen";
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanPickWindow));
        }
    }

    public bool CanPickWindow =>
        _settings.CaptureTarget == "window" && CanEditSettings;

    /* ---- 窗口列表 ---- */
    public sealed class WindowItem
    {
        public IntPtr Handle { get; init; }
        public string Title { get; init; } = "";
        public string Process { get; init; } = "";
        public string Display => string.IsNullOrEmpty(Process) ? Title : $"{Title}  —  {Process}";
        public override string ToString() => Display;
    }

    public ObservableCollection<WindowItem> WindowOptions { get; } = new();

    private WindowItem? _selectedWindow;
    public WindowItem? SelectedWindow
    {
        get => _selectedWindow;
        set
        {
            _selectedWindow = value;
            if (value is not null) _settings.WindowTitle = value.Title;
            OnPropertyChanged();
        }
    }

    public RelayCommand? RefreshWindowsCommand { get; private set; }

    private void RefreshWindows()
    {
        string keep = _settings.WindowTitle;
        WindowOptions.Clear();
        foreach (var w in Services.WindowEnumerator.Enumerate()
                     .OrderBy(w => w.Process)
                     .ThenBy(w => w.Title))
        {
            WindowOptions.Add(new WindowItem
            {
                Handle = w.Handle,
                Title = w.Title,
                Process = w.Process,
            });
        }
        // 尽量恢复上次选择的窗口（句柄会变，按标题匹配）
        SelectedWindow = WindowOptions.FirstOrDefault(x => x.Title == keep)
                         ?? WindowOptions.FirstOrDefault();
        if (WindowOptions.Count == 0)
            ErrorText = "没有找到可投屏的窗口（可能都被最小化了）";
    }

    /// <summary>画面适配方式：完整（保持电脑比例，留黑边）/ 填满（裁剪）。</summary>
    public ObservableCollection<string> AspectOptions { get; } = new() { "完整（保持比例）", "填满（裁剪）", "平铺（拉伸）" };
    public ObservableCollection<int> FpsOptions { get; }
    public ObservableCollection<EncoderItem> Encoders { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand AddManualCommand { get; }
    public RelayCommand CastCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand ShowDevicesCommand { get; }
    public RelayCommand ShowSettingsCommand { get; }
    public RelayCommand SubmitPinCommand { get; }
    public RelayCommand CancelPinCommand { get; }
    public RelayCommand AcceptPrivacyCommand { get; }
    public RelayCommand CancelPrivacyCommand { get; }
    public RelayCommand DismissErrorCommand { get; }

    private DeviceItemViewModel? _selectedDevice;
    public DeviceItemViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value)) CastCommand.RaiseCanExecuteChanged();
        }
    }

    private string _manualAddress = "";
    public string ManualAddress
    {
        get => _manualAddress;
        set => SetProperty(ref _manualAddress, value);
    }

    private bool _isDevicesPage = true;
    public bool IsDevicesPage
    {
        get => _isDevicesPage;
        private set => SetProperty(ref _isDevicesPage, value);
    }

    private bool _isSettingsPage;
    public bool IsSettingsPage
    {
        get => _isSettingsPage;
        private set => SetProperty(ref _isSettingsPage, value);
    }

    private int _aspectIndex;
    public int AspectIndex
    {
        get => _aspectIndex;
        set
        {
            if (!SetProperty(ref _aspectIndex, value)) return;
            _settings.AspectMode = value switch { 1 => "fill", 2 => "stretch", _ => "fit" };
        }
    }

    private int _resolutionIndex;
    public int ResolutionIndex
    {
        get => _resolutionIndex;
        set
        {
            if (!SetProperty(ref _resolutionIndex, value)) return;
            _settings.Resolution = value switch { 1 => "4k", 2 => "1440p", 3 => "1080p", 4 => "720p", 5 => "480p", 6 => "360p", _ => "auto" };
            /* 切换分辨率时给一个匹配的码率。
             * 原来只给 4K/1440p 分了档，1080p 及以下一律 8000 ——
             * 1080p60 用 8000 明显不够，画面会糊；
             * 720p 用 8000 又偏高，白占带宽。按分辨率分档。 */
            if (value > 0) BitrateKbps = value switch
            {
                1 => 40000,   // 4K
                2 => 24000,   // 1440p
                3 => 20000,   // 1080p
                4 => 14000,   // 720p
                5 => 8000,    // 480p
                6 => 5000,    // 360p
                _ => 20000,
            };
        }
    }

    private int _selectedFps = 60;
    public int SelectedFps
    {
        get => _selectedFps;
        set
        {
            if (!SetProperty(ref _selectedFps, value)) return;
            _settings.Fps = value;
        }
    }

    private double _bitrateKbps = 18000;
    public double BitrateKbps
    {
        get => _bitrateKbps;
        set
        {
            if (!SetProperty(ref _bitrateKbps, value)) return;
            _settings.BitrateKbps = (int)value;
            OnPropertyChanged(nameof(BitrateText));
        }
    }

    public string BitrateText => $"{BitrateKbps:0} kbps";

    /* 编码器下拉框改用索引绑定。
     *
     * SelectedItem 绑引用类型，实测即使 SelectedEncoder 的值是对的（Name 为空=自动选择），
     * ComboBox 也不一定刷新 —— 诊断日志里 uiSel=[] 但界面仍显示 hevc_qsv。
     * 索引是值类型，变化一定能触发刷新，和分辨率/帧率两个下拉框保持一致。 */
    public int SelectedEncoderIndex
    {
        get
        {
            var name = _settings.EncoderName;
            for (var i = 0; i < Encoders.Count; i++)
                if (string.Equals(Encoders[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return 0;
        }
        set
        {
            if (value < 0 || value >= Encoders.Count) return;
            _settings.EncoderName = Encoders[value].Name;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedEncoder));
        }
    }

    private EncoderItem? _selectedEncoder;
    public EncoderItem? SelectedEncoder
    {
        get => _selectedEncoder;
        set
        {
            if (!SetProperty(ref _selectedEncoder, value) || value is null) return;
            _settings.EncoderName = value.Name;
        }
    }

    private bool _audioEnabled = true;
    public bool AudioEnabled
    {
        get => _audioEnabled;
        set
        {
            if (!SetProperty(ref _audioEnabled, value)) return;
            _settings.AudioEnabled = value;
        }
    }

    private double _audioOffsetMs;
    public double AudioOffsetMs
    {
        get => _audioOffsetMs;
        set
        {
            if (!SetProperty(ref _audioOffsetMs, value)) return;
            _settings.AudioOffsetMs = (int)value;
            OnPropertyChanged(nameof(AudioOffsetText));
        }
    }

    public string AudioOffsetText => $"{AudioOffsetMs:+0;-0;0} ms";

    /// <summary>v1 不做实际加密，只保留配置项。</summary>
    public bool EncryptionEnabled
    {
        get => _settings.EncryptionEnabled;
        set
        {
            _settings.EncryptionEnabled = value;
            OnPropertyChanged();
        }
    }

    // ── 运行状态 ──────────────────────────────────────────────────────
    private bool _isStreaming;
    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (!SetProperty(ref _isStreaming, value)) return;
            OnPropertyChanged(nameof(CastButtonText));
            OnPropertyChanged(nameof(CanEditSettings));
            StopCommand.RaiseCanExecuteChanged();
            CastCommand.RaiseCanExecuteChanged();
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CastButtonText));
            StopCommand.RaiseCanExecuteChanged();
            CastCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanEditSettings => !IsStreaming;
    public string CastButtonText => IsBusy ? "连接中…" : IsStreaming ? "已投屏" : "投屏";

    private string _stateText = "空闲";
    public string StateText
    {
        get => _stateText;
        private set => SetProperty(ref _stateText, value);
    }

    private string _errorText = "";
    public string ErrorText
    {
        get => _errorText;
        set
        {
            if (!SetProperty(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    private string _statusResolution = "-";
    public string StatusResolution { get => _statusResolution; private set => SetProperty(ref _statusResolution, value); }
    private string _statusFps = "-";
    public string StatusFps { get => _statusFps; private set => SetProperty(ref _statusFps, value); }
    private string _statusBitrate = "-";
    public string StatusBitrate { get => _statusBitrate; private set => SetProperty(ref _statusBitrate, value); }
    private string _statusLatency = "-";
    public string StatusLatency { get => _statusLatency; private set => SetProperty(ref _statusLatency, value); }
    private string _statusLoss = "-";
    public string StatusLoss { get => _statusLoss; private set => SetProperty(ref _statusLoss, value); }
    private string _statusDrift = "-";
    public string StatusDrift { get => _statusDrift; private set => SetProperty(ref _statusDrift, value); }
    private string _statusEncode = "-";
    public string StatusEncode { get => _statusEncode; private set => SetProperty(ref _statusEncode, value); }
    private string _statusDecode = "-";
    public string StatusDecode { get => _statusDecode; private set => SetProperty(ref _statusDecode, value); }
    private string _statusAudio = "-";
    public string StatusAudio { get => _statusAudio; private set => SetProperty(ref _statusAudio, value); }

    // ── 配对 / 隐私浮层 ───────────────────────────────────────────────
    private bool _pinVisible;
    public bool PinVisible
    {
        get => _pinVisible;
        private set
        {
            if (!SetProperty(ref _pinVisible, value)) return;
            SubmitPinCommand.RaiseCanExecuteChanged();
        }
    }

    private string _pinInput = "";
    public string PinInput
    {
        get => _pinInput;
        set
        {
            if (!SetProperty(ref _pinInput, value)) return;
            SubmitPinCommand.RaiseCanExecuteChanged();
        }
    }

    private string _pinTarget = "";
    public string PinTarget { get => _pinTarget; private set => SetProperty(ref _pinTarget, value); }

    private string _pinError = "";
    public string PinError { get => _pinError; private set => SetProperty(ref _pinError, value); }

    private bool _privacyVisible;
    public bool PrivacyVisible
    {
        get => _privacyVisible;
        private set => SetProperty(ref _privacyVisible, value);
    }

    // ── 生命周期 ──────────────────────────────────────────────────────

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await _discovery.StartAsync().ConfigureAwait(true);
            RefreshDevices();
        }
        catch (Exception ex)
        {
            ErrorText = $"设备发现启动失败：{ex.Message}";
        }
    }

    /* 把编码器的最大分辨率换算成人能一眼看懂的档位。 */
    private static string MaxResLabel(int w, int h) => (w, h) switch
    {
        ( >= 7680, _) => "8K",
        ( >= 3840, _) => "4K",
        ( >= 2560, _) => "2K",
        ( >= 1920, _) => "1080p",
        _ => $"{w}×{h}",
    };

    private void LoadEncoders()
    {
        Encoders.Clear();
        Encoders.Add(new EncoderItem { Name = "", Label = "自动选择" });
        try
        {
            foreach (var (name, codec, isHw, maxW, maxH) in NativeEncoder.Enumerate())
            {
                Encoders.Add(new EncoderItem
                {
                    Name = name,
                    /* 标签写「最高 4K」而不是「4096×2304」：
                     * 那个数字是编码器的能力上限，不是实际编码分辨率，
                     * 直接写出来容易被当成「当前就是 4K」。 */
                    Label = $"{name} · {codec} · {(isHw ? "硬件" : "软件")}（最高 {MaxResLabel(maxW, maxH)}）",
                });
            }
        }
        catch (Exception) { }
    }

    /// <summary>
    /// 界面加载完成后重新通知一次下拉框相关属性。
    ///
    /// 构造期发的 OnPropertyChanged 早于 XAML 绑定建立，而 ComboBox 的
    /// SelectedIndex 会先于 ItemsSource 应用 —— 此时集合还是空，索引被当成无效值
    /// 直接丢成 -1，界面上就表现为三个下拉框全部空白（看起来像"选不了"）。
    /// 在 Loaded 之后重新通知，让 WPF 用已填充的集合重新匹配选中项。
    /// </summary>
    public void RefreshSelectionBindings()
    {
        /* SelectedEncoder 必须显式按配置匹配一次。
         *
         * 它是引用类型且从没被赋值过，只发 OnPropertyChanged 是没用的 ——
         * ComboBox 会自己默认选第一项或上一次的项，界面显示和 _settings.EncoderName 脱节。
         * 表现：配置里 EncoderName 为空（自动，实际跑 h264_qsv），
         * 界面上却仍然显示 hevc_qsv。
         * 这里直接给 _selectedEncoder 赋值（走字段，避免 setter 反写配置）。 */
        var match = Encoders.FirstOrDefault(e =>
                        string.Equals(e.Name, _settings.EncoderName, StringComparison.OrdinalIgnoreCase))
                    ?? Encoders.FirstOrDefault();
        if (match is not null && !ReferenceEquals(_selectedEncoder, match))
        {
            _selectedEncoder = match;
            OnPropertyChanged(nameof(SelectedEncoder));
        }

        OnPropertyChanged(nameof(AspectIndex));
        OnPropertyChanged(nameof(ResolutionIndex));
        OnPropertyChanged(nameof(SelectedFps));
        OnPropertyChanged(nameof(SelectedEncoderIndex));
        OnPropertyChanged(nameof(CanEditSettings));
    }

    private void ApplySettingsToUi()
    {
        _aspectIndex = _settings.AspectMode?.ToLowerInvariant() switch
        {
            "fill" => 1,
            "stretch" => 2,
            _ => 0,
        };
        _resolutionIndex = _settings.Resolution switch { "4k" => 1, "1440p" => 2, "1080p" => 3, "720p" => 4, "480p" => 5, "360p" => 6, _ => 0 };
        _selectedFps = _settings.Fps is 30 or 60 ? _settings.Fps : 60;
        _bitrateKbps = Math.Clamp(_settings.BitrateKbps, 2000, 45000);
        _audioEnabled = _settings.AudioEnabled;
        _audioOffsetMs = Math.Clamp(_settings.AudioOffsetMs, -200, 200);

        _selectedEncoder = Encoders.FirstOrDefault(e => e.Name == _settings.EncoderName) ?? Encoders[0];
        OnPropertyChanged(nameof(AspectIndex));
        OnPropertyChanged(nameof(ResolutionIndex));
        OnPropertyChanged(nameof(SelectedFps));
        OnPropertyChanged(nameof(BitrateKbps));
        OnPropertyChanged(nameof(BitrateText));
        OnPropertyChanged(nameof(AudioEnabled));
        OnPropertyChanged(nameof(AudioOffsetMs));
        OnPropertyChanged(nameof(AudioOffsetText));
        OnPropertyChanged(nameof(SelectedEncoder));
    }

    private void PersistSettings()
    {
        if (SelectedEncoder is not null) _settings.EncoderName = SelectedEncoder.Name;
        _settings.BitrateKbps = (int)BitrateKbps;
        _settings.Fps = SelectedFps;
        _settings.AudioEnabled = AudioEnabled;
        _settings.AudioOffsetMs = (int)AudioOffsetMs;
        _settings.Save();
    }

    // ── 设备列表 ──────────────────────────────────────────────────────

    private void RefreshDevices()
    {
        if (_disposed) return;

        IReadOnlyList<DiscoveredDevice> snapshot;
        try { snapshot = _discovery.Snapshot(); }
        catch { return; }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in snapshot)
        {
            seen.Add(d.TvId);
            bool online = _discovery.IsOnline(d);
            bool paired = _settings.Tokens.ContainsKey(d.TvId);
            if (_deviceIndex.TryGetValue(d.TvId, out var item))
            {
                item.Update(d, online, paired);
            }
            else
            {
                item = new DeviceItemViewModel(d, online, paired);
                _deviceIndex[d.TvId] = item;
                Devices.Add(item);
            }

            if (SelectedDevice is null && online) SelectedDevice = item;
        }

        foreach (var key in _deviceIndex.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (_deviceIndex.Remove(key, out var old))
            {
                Devices.Remove(old);
                if (ReferenceEquals(SelectedDevice, old)) SelectedDevice = null;
            }
        }

        CastCommand.RaiseCanExecuteChanged();
    }

    private bool CanCast() => !IsStreaming && !IsBusy && SelectedDevice is { IsOnline: true };

    private async Task RefreshAsync()
    {
        try { await _discovery.ProbeAsync().ConfigureAwait(true); }
        catch (Exception ex) { ErrorText = ex.Message; }
        RefreshDevices();
    }

    private async Task AddManualAsync()
    {
        ErrorText = "";
        string addr = ManualAddress.Trim();
        if (addr.Length == 0)
        {
            ErrorText = "请输入 IP 或 IP:PORT";
            return;
        }
        try
        {
            await _discovery.AddManualAsync(addr).ConfigureAwait(true);
            RefreshDevices();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
    }

    // ── 投屏 ──────────────────────────────────────────────────────────

    private static (int w, int h) ResolutionSize(string res) => res switch
    {
        "4k" => (3840, 2160),
        "1440p" => (2560, 1440),
        "1080p" => (1920, 1080),
        "720p" => (1280, 720),
        "480p" => (854, 480),
        "360p" => (640, 360),
        _ => (0, 0),
    };

    private async Task CastAsync()
    {
        var item = SelectedDevice;
        if (item is null) return;
        ErrorText = "";

        if (!item.IsOnline)
        {
            ErrorText = "设备已离线，请刷新后重试";
            return;
        }

        if (AutoPin is not null) _settings.AudioPrivacyAccepted = true;

        if (AudioEnabled && !_settings.AudioPrivacyAccepted)
        {
            PrivacyVisible = true;
            _privacyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool accepted = await _privacyTcs.Task.ConfigureAwait(true);
            PrivacyVisible = false;
            if (!accepted) return;
        }

        PersistSettings();

        var dev = item.Device;
        string nonce = _discovery.NonceOf(dev.TvId) ?? "";
        _settings.Tokens.TryGetValue(dev.TvId, out var token);

        var (w, h) = ResolutionSize(_settings.Resolution);
        var options = new CastOptions
        {
            Width = w,
            Height = h,
            Fps = SelectedFps,
            BitrateKbps = (int)BitrateKbps,
            EncoderName = SelectedEncoder?.Name ?? "",
            AudioEnabled = AudioEnabled,
            AudioOffsetMs = (int)AudioOffsetMs,
            AudioPadMs = 24,
            // 0=裁剪填满 1=完整适配(黑边) 2=平铺拉伸
            ScaleMode = _settings.AspectMode?.ToLowerInvariant() switch
            {
                "fill" => 0,
                "stretch" => 2,
                _ => 1,
            },
            Quality = Math.Clamp(_settings.EncodeQuality, 0, 2),
            CaptureBackend = _settings.CaptureBackend?.ToLowerInvariant() switch
            {
                "wgc" => 1,
                "dxgi" => 2,
                "gdi" => 3,
                _ => 0,     // auto
            },
            WindowHandle = _settings.CaptureTarget == "window"
                ? (SelectedWindow?.Handle ?? 0)
                : 0,
        };

        IsBusy = true;
        UiLog.Write($"cast: start {dev.Name} {dev.Address}:{dev.TcpPort} nonce={(nonce.Length > 4 ? nonce[..4] : "-")} token={(string.IsNullOrEmpty(token) ? "none" : "yes")}");
        try
        {
            Func<CancellationToken, Task<string?>> prompt = AutoPin is null
                ? PromptPinAsync
                : _ => Task.FromResult<string?>(AutoPin);
            await Task.Run(() => _session.StartAsync(dev, nonce, token, options, prompt))
                .ConfigureAwait(true);

            if (!string.IsNullOrEmpty(_session.SessionToken))
            {
                _settings.Tokens[dev.TvId] = _session.SessionToken;
                _settings.Save();
                item.IsPaired = true;
            }
            /* 记录最终生效的参数。
             * selftest 能看清画面而 UI 不行时，只有对比这里才找得到差异 ——
             * 之前 UI 日志只记状态变化，配置差异完全看不出来。 */
            UiLog.Write($"cast: streaming active={_session.ActiveConfig}");
            UiLog.Write($"cast: opts {options.Width}x{options.Height}@{options.Fps} " +
                        $"{options.BitrateKbps}kbps q={options.Quality} scale={options.ScaleMode} " +
                        $"backend={options.CaptureBackend} win={options.WindowHandle} " +
                        $"encName=[{options.EncoderName}] uiSel=[{SelectedEncoder?.Name}] " +
                        $"cfg=[{_settings.EncoderName}]");
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            UiLog.Write($"cast: failed {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            UpdateStatusFromSession();
        }
    }

    private async Task StopAsync()
    {
        try { await _session.StopAsync().ConfigureAwait(true); }
        catch (Exception ex) { ErrorText = ex.Message; }
        UpdateStatusFromSession();
    }

    /// <summary>由 CastSession 在后台线程调用，切回 UI 线程弹配对码输入。</summary>
    private Task<string?> PromptPinAsync(CancellationToken ct)
    {
        return _dispatcher.InvokeAsync(() =>
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pinTcs = tcs;
            PinInput = "";
            PinError = "";
            PinTarget = SelectedDevice?.Name ?? "";
            PinVisible = true;

            ct.Register(() => _dispatcher.InvokeAsync(() =>
            {
                if (_pinTcs == tcs) PinVisible = false;
                tcs.TrySetResult(null);
            }));

            return tcs.Task;
        }).Task.Unwrap();
    }

    private void SubmitPin()
    {
        if (PinInput.Length != 6)
        {
            PinError = "请输入电视上显示的 6 位数字";
            return;
        }
        PinVisible = false;
        _pinTcs?.TrySetResult(PinInput.Trim());
        _pinTcs = null;
    }

    private void CancelPin()
    {
        PinVisible = false;
        _pinTcs?.TrySetResult(null);
        _pinTcs = null;
    }

    private void AcceptPrivacy()
    {
        _settings.AudioPrivacyAccepted = true;
        _settings.Save();
        PrivacyVisible = false;
        _privacyTcs?.TrySetResult(true);
        _privacyTcs = null;
    }

    private void CancelPrivacy()
    {
        PrivacyVisible = false;
        _privacyTcs?.TrySetResult(false);
        _privacyTcs = null;
    }

    // ── 会话事件 ──────────────────────────────────────────────────────

    private void OnSessionStateChanged(SessionState state)
    {
        _dispatcher.InvokeAsync(() =>
        {
            StateText = state switch
            {
                SessionState.Idle => "空闲",
                SessionState.DeviceSelected => "已选择设备",
                SessionState.Pairing => "配对中…",
                SessionState.Starting => "正在开流…",
                SessionState.Streaming => "投屏中",
                SessionState.Reconfiguring => "参数调整中…",
                SessionState.Stopping => "正在停止…",
                _ => state.ToString(),
            };

            IsStreaming = state is SessionState.Streaming or SessionState.Reconfiguring or SessionState.Starting;
            CastCommand.RaiseCanExecuteChanged();
            UpdateStatusFromSession();
        });
    }

    private void OnSessionStats(SessionStats stats)
    {
        /* 每 10 个 stats（约 10s）落一行盘。
         * 实测出现过「帧率 59→39→59」的波动但 active= 日志没有重配记录，
         * 说明掉帧发生在采集/编码/发送链路，不是自适应降档 ——
         * 只有把 stats 连同 PipelineDiag 一起记下来才能定位是哪一段掉的。 */
        if ((++_statsSamples % 10) == 0)
        {
            string diag = "";
            try { diag = _session.PipelineDiag ?? ""; } catch { }
            UiLog.Write($"stats {stats.Width}x{stats.Height}@{stats.Fps} {stats.BitrateKbps}kbps " +
                        $"recv={stats.RecvFps:0.0} lost={stats.LostRate * 100:0.00}% rtt={stats.RttMs} " +
                        $"decQ={stats.DecQueue} enc={stats.EncodeMs:0.0} | {diag}");
        }
        _dispatcher.InvokeAsync(() => ApplyStats(stats));
    }

    private int _statsSamples;

    private void UpdateStatusFromSession()
    {
        var stats = _session.LastStats;
        if (stats is not null) ApplyStats(stats);
        if (_session.State == SessionState.Idle && !IsBusy)
        {
            IsStreaming = false;
            StatusAudio = AudioEnabled ? "开" : "关";
        }
    }

    private void ApplyStats(SessionStats s)
    {
        StatusResolution = $"{s.Width}×{s.Height}";
        StatusFps = $"{s.Fps} fps";
        StatusBitrate = $"{s.BitrateKbps} kbps";
        StatusLatency = $"{s.RttMs} ms";
        StatusLoss = $"{s.LostRate * 100:0.00}%";
        StatusDrift = $"{s.AvDriftMs} ms";
        StatusEncode = $"{s.EncodeMs:0.0} ms";
        StatusDecode = $"{s.DecMs:0.0} ms";
        StatusAudio = s.AudioEnabled ? "开" : "关";
    }

    public void Shutdown()
    {
        PersistSettings();
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        try { _session.DisposeAsync().AsTask().Wait(1500); } catch { }
        try { _discovery.DisposeAsync().AsTask().Wait(1500); } catch { }
    }
}
