using System.Collections.ObjectModel;
using System.Globalization;
using RapooControl.Device;

namespace RapooControl.ViewModels;

/// <summary>Editable DPI stages and polling rate, prepared against one <see cref="Snapshot"/>.</summary>
public sealed class DpiPageViewModel : ObservableObject
{
    private readonly MainViewModel _shell;
    private Snapshot? _saved;
    private int _stageCount = 4;
    private int _currentStage = 2;
    private int? _chosenRate; // only a rate the user picked is ever written
    private bool _isBusy;

    public DpiPageViewModel(MainViewModel shell)
    {
        _shell = shell;
        for (var i = 1; i <= DpiConfig.Slots; i++)
        {
            var stage = new DpiStageViewModel(i, Math.Min(800 << (i - 1), DpiConfig.MaxDpi));
            stage.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsDirty));
            Stages.Add(stage);
        }
        SetStageCount(_stageCount);
    }

    public ObservableCollection<DpiStageViewModel> Stages { get; } = [];

    public IReadOnlyList<int> StageCountOptions { get; } = Enumerable.Range(1, DpiConfig.Slots).ToArray();

    public IReadOnlyList<int> CurrentStageOptions => Enumerable.Range(1, _stageCount).ToArray();

    private int[] Rates => Protocol.PollingRates.Where(rate => rate <= (_saved?.Model.MaxRateHz ?? 4000)).ToArray();

    public IReadOnlyList<string> PollingRateOptions =>
        Rates.Select(rate => rate.ToString("N0", CultureInfo.InvariantCulture) + " Hz").ToArray();

    public int StageCount => _stageCount;

    public int CurrentStage => _currentStage;

    public int StageCountIndex
    {
        get => _stageCount - 1;
        set
        {
            if (value >= 0)
            {
                SetStageCount(value + 1);
            }
        }
    }

    public int CurrentStageIndex
    {
        get => _currentStage - 1;
        set
        {
            if (value >= 0 && SetProperty(ref _currentStage, Math.Clamp(value + 1, 1, _stageCount), nameof(CurrentStage)))
            {
                Notify(nameof(CurrentStageIndex), nameof(IsDirty));
            }
        }
    }

    /// <summary>What the list shows: the user's pick, else the mouse's rate clamped to this connection.</summary>
    public int PollingRateHz => _chosenRate ?? Rates.LastOrDefault(rate => rate <= (_saved?.PollingRateHz ?? 1000), Rates[0]);

    public int PollingRateIndex
    {
        get => Array.IndexOf(Rates, PollingRateHz);
        set
        {
            if (value >= 0 && value < Rates.Length && value != PollingRateIndex)
            {
                _chosenRate = Rates[value];
                Notify(nameof(PollingRateHz), nameof(PollingRateIndex), nameof(IsDirty));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanEdit));
            }
        }
    }

    public bool HasConfiguration => _saved is not null;

    public bool CanEdit => HasConfiguration && _shell.CanConfigureDevice && !_isBusy;

    public bool IsDirty => _saved is { } saved && (Draft() != saved.Dpi || (_chosenRate is { } rate && rate != saved.PollingRateHz));

    public void Load(Snapshot snapshot)
    {
        foreach (var stage in snapshot.Dpi.Stages)
        {
            Stages[stage.Index - 1].X = stage.X;
            Stages[stage.Index - 1].Y = stage.Y;
        }
        _saved = snapshot;
        SetStageCount(snapshot.Dpi.StageCount);
        _currentStage = snapshot.Dpi.CurrentStage;
        _chosenRate = null;
        Notify(nameof(CurrentStage), nameof(CurrentStageIndex), nameof(PollingRateOptions), nameof(PollingRateHz),
            nameof(PollingRateIndex), nameof(HasConfiguration), nameof(CanEdit), nameof(IsDirty));
    }

    public async Task ApplyAsync()
    {
        if (_saved is not { } saved)
        {
            return;
        }
        var dpi = Draft();
        Load(await _shell.Device.ApplyAsync(saved.Generation, new Changes(
            PollingRateHz: _chosenRate is { } rate && rate != saved.PollingRateHz ? rate : null,
            Dpi: dpi != saved.Dpi ? dpi : null)));
    }

    /// <summary>Called by the shell: a new mouse discards the loaded configuration.</summary>
    internal void ShellChanged(bool deviceChanged)
    {
        if (deviceChanged)
        {
            _saved = null;
        }
        Notify(nameof(HasConfiguration), nameof(CanEdit), nameof(IsDirty));
    }

    internal void RefreshLocalization()
    {
        foreach (var stage in Stages)
        {
            stage.RefreshLocalization();
        }
    }

    private DpiConfig Draft() => new(_stageCount, _currentStage,
        Stages.Select(stage => new DpiStage(stage.Index, (int)stage.X, (int)stage.Y)).ToArray());

    private void SetStageCount(int count)
    {
        _stageCount = Math.Clamp(count, 1, DpiConfig.Slots);
        _currentStage = Math.Min(_currentStage, _stageCount);
        foreach (var stage in Stages)
        {
            stage.IsVisible = stage.Index <= _stageCount;
        }
        Notify(nameof(StageCount), nameof(StageCountIndex), nameof(CurrentStage), nameof(CurrentStageIndex),
            nameof(CurrentStageOptions), nameof(IsDirty));
    }

    private void Notify(params string[] names) => Array.ForEach(names, OnPropertyChanged);
}
