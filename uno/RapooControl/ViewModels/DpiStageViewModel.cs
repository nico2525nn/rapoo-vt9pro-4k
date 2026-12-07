using RapooControl.Device;
using RapooControl.Services;

namespace RapooControl.ViewModels;

/// <summary>One editable DPI stage row; values snap to the sensor's 50 DPI grid.</summary>
public sealed class DpiStageViewModel(int index, int dpi) : ObservableObject
{
    private double _x = dpi;
    private double _y = dpi;
    private bool _isVisible = true;

    public int Index { get; } = index;

    public string Label => LocalizationService.Instance.IsJapanese ? $"ステージ {Index}" : $"Stage {Index}";

    public string XLabel => $"{Label} X DPI";

    public string YLabel => $"{Label} Y DPI";

    public double X
    {
        get => _x;
        set => SetProperty(ref _x, Snap(value, _x));
    }

    public double Y
    {
        get => _y;
        set => SetProperty(ref _y, Snap(value, _y));
    }

    public bool IsVisible
    {
        get => _isVisible;
        set => SetProperty(ref _isVisible, value);
    }

    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(XLabel));
        OnPropertyChanged(nameof(YLabel));
    }

    private static double Snap(double value, double fallback) =>
        double.IsFinite(value) ? DpiConfig.Normalize((int)Math.Round(value)) : fallback;
}
