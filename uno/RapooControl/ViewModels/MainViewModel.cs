using RapooControl.Device;
using RapooControl.Services;

namespace RapooControl.ViewModels;

/// <summary>Shell status shared by the header, the pages, and the tray.</summary>
public sealed class MainViewModel : ObservableObject
{
    private static readonly string[] StatusProperties =
    [
        nameof(DeviceName), nameof(FirmwareText), nameof(BatteryPercent), nameof(IsCharging), nameof(IsDeviceConnected),
        nameof(HasBattery), nameof(IsSleeping), nameof(Mode), nameof(BatteryText), nameof(TrayTooltip),
        nameof(ConnectionMessage), nameof(HasConnectionMessage), nameof(SettingsNotice), nameof(DpiNotice),
        nameof(HasDpiNotice), nameof(IsDemoMode), nameof(IsPassive), nameof(CanConfigureDevice), nameof(DeviceGeneration),
    ];

    private readonly LocalizationService _loc = LocalizationService.Instance;
    private Action<Action> _post = action => action();
    private DeviceState _state;
    private string? _error;

    public MainViewModel(DeviceService device)
    {
        Device = device;
        _state = device.State;
        Dpi = new DpiPageViewModel(this);
        device.StateChanged += state => _post(() => Apply(state));
    }

    public DeviceService Device { get; }

    public DpiPageViewModel Dpi { get; }

    /// <summary>Routes device-thread events onto the window dispatcher.</summary>
    public void AttachDispatcher(Action<Action> post)
    {
        _post = post;
        post(() => Apply(Device.State));
    }

    private Connection.Connected? Connected => _state.Connection as Connection.Connected;

    public string DeviceName => _loc.T(Connected?.Model.Name ?? "Rapoo VT9 Pro 4K");

    public string FirmwareText => Connected?.Firmware?.Mouse ?? "—";

    public string DongleFirmwareText => Connected?.Firmware?.Dongle ?? "—";

    public int BatteryPercent => Connected?.Battery?.Percent ?? -1;

    public bool IsCharging => Connected?.Battery?.Charging == true;

    public bool IsDeviceConnected => Connected is not null;

    public bool HasBattery => BatteryPercent >= 0;

    public bool IsSleeping => Connected?.Asleep == true;

    public PollingMode Mode => _state.Mode;

    public bool IsPassive => _state.Mode == PollingMode.Passive;

    public bool IsDemoMode => _state.Demo;

    /// <summary>Changes whenever a different mouse (or the same one again) is opened.</summary>
    public long DeviceGeneration => Connected?.Generation ?? 0;

    public bool CanConfigureDevice => Connected is { Asleep: false, Battery: not null } && !IsPassive;

    public string BatteryText => Connected?.Battery is not { } battery
        ? _loc.T("未取得")
        : battery.Charging ? $"{battery.Percent}% · {_loc.T("充電中")}" : $"{battery.Percent}%";

    public string TrayTooltip => $"{DeviceName} — {BatteryText}";

    public string ConnectionMessage => _state.Connection switch
    {
        Connection.Searching { Error: DeviceError.Permission } => _loc.T(DeviceException.Describe(DeviceError.Permission)),
        Connection.Searching { Error: { } error } => _loc.Format("デバイスエラー: {0}", _loc.Error(DeviceException.Describe(error))),
        Connection.Searching => _loc.T(DeviceException.Describe(DeviceError.NotFound)),
        Connection.Updating => _loc.T(DeviceException.Describe(DeviceError.Updating)),
        Connection.Connected { Asleep: true } => _loc.T(DeviceException.Describe(DeviceError.Asleep)),
        Connection.Connected { Battery: null } when !IsPassive => _loc.T("マウスからの応答を待っています。マウスを動かしてください。"),
        _ => string.Empty,
    };

    public bool HasConnectionMessage => ConnectionMessage.Length > 0;

    public string SettingsNotice => IsPassive ? _loc.T(DeviceException.Describe(DeviceError.Locked)) : ConnectionMessage;

    public string DpiNotice => SettingsNotice;

    public bool HasDpiNotice => DpiNotice.Length > 0;

    public bool HasError => _error is not null;

    public string ErrorMessage => _error is null ? string.Empty : _loc.Error(_error);

    /// <summary>Tray "refresh": a fresh read, errors surface in the header.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            await Device.ReadAsync();
            ClearError();
        }
        catch (DeviceException ex)
        {
            SetError(ex.Message);
        }
    }

    public void RefreshLocalization()
    {
        Array.ForEach(StatusProperties, OnPropertyChanged);
        OnPropertyChanged(nameof(ErrorMessage));
        Dpi.RefreshLocalization();
    }

    public void SetError(string message)
    {
        _error = message;
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ErrorMessage));
    }

    public void ClearError()
    {
        if (_error is not null)
        {
            _error = null;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ErrorMessage));
        }
    }

    private void Apply(DeviceState state)
    {
        var generation = DeviceGeneration;
        _state = state;
        if (state.Connection is Connection.Connected)
        {
            ClearError();
        }
        Array.ForEach(StatusProperties, OnPropertyChanged);
        Dpi.ShellChanged(deviceChanged: generation != DeviceGeneration);
    }
}
