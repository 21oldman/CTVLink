using CTVLink.Core;
using CTVLink.Host.Mvvm;

namespace CTVLink.Host.ViewModels;

/// <summary>设备列表项。包装 DiscoveredDevice 并派生展示字段与在线/配对状态。</summary>
public sealed class DeviceItemViewModel : ObservableObject
{
    private DiscoveredDevice _device;
    private bool _online;
    private bool _paired;

    public DeviceItemViewModel(DiscoveredDevice device, bool online, bool paired)
    {
        _device = device;
        _online = online;
        _paired = paired;
    }

    public DiscoveredDevice Device => _device;

    public string TvId => _device.TvId;

    public string Name => _device.Name;

    public string Model => string.IsNullOrEmpty(_device.Model) ? "未知型号" : _device.Model;

    public string AddressText => $"{_device.Address}:{_device.TcpPort}";

    public string CapsText => $"{_device.MaxWidth}×{_device.MaxHeight} · {string.Join("/", _device.Codecs)}";

    public bool IsOnline
    {
        get => _online;
        set
        {
            if (SetProperty(ref _online, value)) OnPropertyChanged(nameof(StatusText));
        }
    }

    public bool IsPaired
    {
        get => _paired;
        set
        {
            if (SetProperty(ref _paired, value)) OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusText => !IsOnline ? "离线" : IsPaired ? "已配对" : "待配对";

    public string StatusColor => !IsOnline ? "#FF9AA0A6" : IsPaired ? "#FF22C55E" : "#FFF59E0B";

    public void Update(DiscoveredDevice device, bool online, bool paired)
    {
        _device = device;
        IsOnline = online;
        IsPaired = paired;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(AddressText));
        OnPropertyChanged(nameof(CapsText));
    }
}
