using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace RapooControl.Device;

public enum PollingMode
{
    /// <summary>Battery query every minute.</summary>
    Normal,

    /// <summary>Battery query every five minutes.</summary>
    LowFrequency,

    /// <summary>0-TX: only the notification collection is open; nothing is ever sent.</summary>
    Passive,
}

/// <summary>Where the device connection stands. Exactly one case holds.</summary>
public abstract record Connection
{
    /// <summary>No mouse is open. <paramref name="Error"/> is null when none is attached.</summary>
    public sealed record Searching(DeviceError? Error) : Connection;

    /// <summary>The official updater owns the mouse; no handle is open.</summary>
    public sealed record Updating : Connection;

    /// <summary>A mouse is open. <paramref name="Battery"/> is null until the first reading.</summary>
    public sealed record Connected(Model Model, long Generation, Battery? Battery, bool Asleep, int ActiveDpi, int PollingRateHz, Firmware? Firmware) : Connection;
}

public sealed record DeviceState(Connection Connection, PollingMode Mode, bool Demo);

/// <summary>
/// Owns the mouse. Every HID exchange, timer, and notification runs on one thread, so a write and its
/// read-back can never interleave with a poll, a reconnect, or a demo switch. A write names the
/// <see cref="Snapshot.Generation"/> it was prepared against and is refused if the mouse changed since.
/// </summary>
public sealed class DeviceService : IDisposable
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SleepGrace = TimeSpan.FromSeconds(10);

    private readonly BlockingCollection<Action> _jobs = [];
    private readonly IHidProvider _hardware;
    private readonly VirtualMouse _virtual = new();
    private readonly PresetStore _presets;
    private readonly string _settingsPath;
    private readonly Thread _thread;

    private MouseClient? _client;
    private long _generation;
    private Process? _updater;
    private DateTime _nextProbe, _nextPoll, _lastBatteryOk, _lastWake;
    private volatile Snapshot? _snapshot;
    private volatile DeviceState _state;

    public DeviceService(string dataDirectory, IHidProvider? hardware = null, bool demo = false)
    {
        _hardware = hardware ?? new LazyNativeProvider();
        _presets = new PresetStore(dataDirectory);
        _settingsPath = Path.Combine(dataDirectory, "bridge-prefs.json");
        _state = new DeviceState(new Connection.Searching(null), LoadMode(), demo);
        _thread = new Thread(Run) { IsBackground = true, Name = "rapoo-device" };
        _thread.Start();
    }

    /// <summary>Raised on the device thread.</summary>
    public event Action<DeviceState>? StateChanged;

    public DeviceState State => _state;

    /// <summary>The last full read of the current mouse, or null.</summary>
    public Snapshot? Cached => _snapshot;

    // ---- public operations: each runs on the device thread ----

    public Task<Snapshot> ReadAsync() => Run(Read);

    public Task<Snapshot> SetDpiAsync(long generation, DpiConfig dpi) =>
        Run(() => Write(generation, c => c.SetDpi(dpi), s => s.Dpi == dpi.Normalized()));

    public Task<Snapshot> SetPollingRateAsync(long generation, int hz) =>
        Run(() => Write(generation, c => c.SetPollingRate(hz), s => s.PollingRateHz == hz));

    public Task<Snapshot> SetSensorAsync(long generation, SensorConfig sensor) =>
        Run(() => Write(generation, c => c.SetSensor(sensor), s => s.Sensor == sensor));

    public Task<Snapshot> SetButtonsAsync(long generation, IReadOnlyList<ButtonMapping> buttons) =>
        Run(() => Write(generation, c => c.SetButtons(buttons), s => SameButtons(s.Buttons, buttons)));

    public Task<Snapshot> FactoryResetAsync(long generation) =>
        Run(() => Write(generation, c => { c.FactoryReset(); return 1; }, _ => true));

    public Task<IReadOnlyList<Preset>> ListPresetsAsync() => Run(_presets.List);

    public Task<Preset> SavePresetAsync(string name, string? description) => Run(() =>
    {
        var preset = Preset.From(Read(), name, description, DateTimeOffset.UtcNow);
        _presets.Save(preset);
        return preset;
    });

    public Task DeletePresetAsync(string id) => Run(() => { _presets.Delete(id); return true; });

    public Task<Snapshot> ApplyPresetAsync(long generation, string id) => Run(() =>
    {
        var preset = _presets.Get(id);
        var current = _snapshot ?? Read();
        var dpi = preset.ToDpi(current.Dpi).Normalized();
        var sensor = preset.ToSensor();
        var buttons = preset.ToButtons();
        var rate = Math.Min(preset.PollingHz, current.Model.MaxRateHz);
        // Validate every step before the first write so a bad preset cannot be half applied.
        if (preset.ProtocolGen != 0 && preset.ProtocolGen != current.Opcodes.Gen)
        {
            throw new DeviceException(DeviceError.Invalid, "preset is for another hardware generation");
        }
        Protocol.ValidateSensor(sensor, current.Opcodes);
        if (buttons is not null) { Protocol.ValidateButtons(buttons); }
        if (rate > 0) { Protocol.EncodePollingRate(rate); }
        return Write(generation, client =>
        {
            var steps = new List<Func<int>> { () => client.SetDpi(dpi), () => client.SetSensor(sensor) };
            if (rate > 0) { steps.Insert(0, () => client.SetPollingRate(rate)); }
            if (buttons is not null) { steps.Add(() => client.SetButtons(buttons)); }
            var written = 0;
            foreach (var step in steps)
            {
                try
                {
                    written += step();
                }
                catch (DeviceException ex) when (written > 0 && ex.Error != DeviceError.Partial)
                {
                    throw new DeviceException(DeviceError.Partial, ex.Message);
                }
            }
            return written;
        }, s => (rate <= 0 || s.PollingRateHz == rate) && s.Dpi == dpi && s.Sensor == sensor &&
                (buttons is null || SameButtons(s.Buttons, buttons)));
    });

    public Task<Snapshot> SetDemoAsync(bool demo) => Run(() =>
    {
        EnsureNotUpdating();
        Publish(_state with { Demo = demo, Mode = demo && _state.Mode == PollingMode.Passive ? PollingMode.Normal : _state.Mode });
        Reconnect();
        return Read();
    });

    public Task SetModeAsync(PollingMode mode) => Run(() =>
    {
        EnsureNotUpdating();
        var reopen = (mode == PollingMode.Passive) != (_state.Mode == PollingMode.Passive);
        Publish(_state with { Mode = mode });
        SaveMode(mode);
        if (reopen)
        {
            Reconnect();
        }
        _nextPoll = DateTime.UtcNow;
        return true;
    });

    /// <summary>Releases the mouse to the official tool until it and its FirmwareExe child exit.</summary>
    public Task LaunchUpdaterAsync(string path) => Run(() =>
    {
        if (!Path.IsPathFullyQualified(path) ||
            Path.GetFileName(path).ToLowerInvariant() is not ("rapoogamedev.exe" or "firmwareexe.exe"))
        {
            throw new DeviceException(DeviceError.Invalid, "RapooGameDev.exe / FirmwareExe.exe");
        }
        Close(new Connection.Updating());
        _updater = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) })
            ?? throw new DeviceException(DeviceError.Io, "the updater did not start");
        return true;
    });

    public void Dispose()
    {
        _jobs.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    // ---- device thread ----

    private Task<T> Run<T>(Func<T> operation)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Add(() =>
        {
            try
            {
                completion.SetResult(operation());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return completion.Task;
    }

    private void Run()
    {
        while (!_jobs.IsCompleted)
        {
            try
            {
                if (_jobs.TryTake(out var job, TimeSpan.FromSeconds(1)))
                {
                    job();
                }
                Tick(DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is DeviceException or IOException or UnauthorizedAccessException)
            {
                Close(new Connection.Searching((ex as DeviceException)?.Error ?? DeviceError.Io));
            }
        }
        Close(new Connection.Searching(null));
    }

    /// <summary>For the notification thread: after shutdown the event is simply dropped.</summary>
    private void Post(Action action)
    {
        try
        {
            _jobs.Add(action);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Tick(DateTime now)
    {
        if (_updater is not null)
        {
            var children = Process.GetProcessesByName("FirmwareExe");
            Array.ForEach(children, child => child.Dispose());
            if (!_updater.HasExited || children.Length > 0)
            {
                return;
            }
            _updater = null;
            _nextProbe = now;
        }
        if (now >= _nextProbe)
        {
            _nextProbe = now + ProbeInterval;
            if (_client is null || !_client.IsPresentIn(Provider.Enumerate()))
            {
                Reconnect();
                return;
            }
        }
        if (_client is not null && _state.Mode != PollingMode.Passive && now >= _nextPoll)
        {
            PollBattery(now);
        }
    }

    private IHidProvider Provider => _state.Demo ? _virtual : _hardware;

    private void Reconnect()
    {
        Close(new Connection.Searching(null));
        var generation = _generation + 1;
        try
        {
            _client = MouseClient.Open(Provider, _state.Mode == PollingMode.Passive, fast: _state.Demo,
                n => Post(() => OnNotification(generation, n)),
                _ => Post(() => { if (generation == _generation) { Reconnect(); } }));
        }
        catch (DeviceException ex)
        {
            Close(new Connection.Searching(ex.Error == DeviceError.NotFound ? null : ex.Error));
            return;
        }
        _generation = generation;
        var model = _state.Demo ? _client.Model with { Name = _client.Model.Name + " (デモ)" } : _client.Model;
        Publish(_state with { Connection = new Connection.Connected(model, generation, null, false, 0, 0, null) });
        if (_state.Mode != PollingMode.Passive)
        {
            try
            {
                Read();
            }
            catch (DeviceException ex) when (ex.Error == DeviceError.Asleep)
            {
            }
        }
    }

    private void Close(Connection next)
    {
        _client?.Dispose();
        _client = null;
        _snapshot = null;
        Publish(_state with { Connection = next });
    }

    private void OnNotification(long generation, Notification notification)
    {
        if (generation != _generation || _client is null)
        {
            return;
        }
        var now = DateTime.UtcNow;
        switch (notification)
        {
            case Notification.BatteryChanged { Battery: { } battery }:
                Online(battery, now);
                break;
            case Notification.BatteryChanged:
                Asleep(transient: false, now);
                break;
            case Notification.Wake when _state.Mode != PollingMode.Passive && now - _lastWake > TimeSpan.FromSeconds(1.2):
                _lastWake = now;
                PollBattery(now);
                break;
        }
    }

    private void PollBattery(DateTime now)
    {
        _nextPoll = now + (_state.Mode == PollingMode.LowFrequency ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(1));
        if (Client.ReadBattery() is { } battery)
        {
            Online(battery, now);
        }
        else
        {
            Asleep(transient: true, now);
        }
    }

    private void Online(Battery battery, DateTime now)
    {
        _lastBatteryOk = now;
        Update(c => c with { Battery = battery, Asleep = false });
    }

    /// <summary>A busy dongle can answer "pending" right after a good reading; do not flash "asleep" for that.</summary>
    private void Asleep(bool transient, DateTime now)
    {
        if (transient && now - _lastBatteryOk < SleepGrace)
        {
            _nextPoll = now + TimeSpan.FromSeconds(2);
            return;
        }
        Update(c => c with { Asleep = true, Battery = c.Battery is { } b ? b with { Charging = false } : null });
    }

    private MouseClient Client => _client ?? throw new DeviceException(_updater is null ? DeviceError.NotFound : DeviceError.Updating);

    /// <summary>A full fresh read; 0-TX returns the last read instead of sending anything.</summary>
    private Snapshot Read()
    {
        var client = Client;
        if (_state.Mode == PollingMode.Passive)
        {
            return _snapshot ?? throw new DeviceException(DeviceError.Locked);
        }
        try
        {
            return Remember(client.ReadSnapshot(_generation));
        }
        catch (DeviceException ex) when (ex.Error == DeviceError.Asleep)
        {
            Asleep(transient: false, DateTime.UtcNow);
            throw;
        }
    }

    private Snapshot Write(long generation, Func<MouseClient, int> write, Func<Snapshot, bool> applied)
    {
        var client = Client;
        if (_state.Mode == PollingMode.Passive)
        {
            throw new DeviceException(DeviceError.Locked);
        }
        if (generation != _generation)
        {
            throw new DeviceException(DeviceError.DeviceChanged);
        }
        write(client);
        Snapshot after;
        try
        {
            after = Remember(client.ReadSnapshot(_generation));
        }
        catch (DeviceException ex)
        {
            throw new DeviceException(DeviceError.VerifyFailed, ex.Message);
        }
        return applied(after) ? after : throw new DeviceException(DeviceError.VerifyFailed);
    }

    private Snapshot Remember(Snapshot snapshot)
    {
        _snapshot = snapshot;
        _lastBatteryOk = DateTime.UtcNow;
        var dpi = snapshot.Dpi.Stages[snapshot.Dpi.CurrentStage - 1].X;
        Update(c => c with { Battery = snapshot.Battery, Asleep = false, ActiveDpi = dpi, PollingRateHz = snapshot.PollingRateHz, Firmware = snapshot.Firmware });
        return snapshot;
    }

    private void Update(Func<Connection.Connected, Connection.Connected> change)
    {
        if (_state.Connection is Connection.Connected connected)
        {
            Publish(_state with { Connection = change(connected) });
        }
    }

    private void Publish(DeviceState state)
    {
        if (state != _state)
        {
            _state = state;
            StateChanged?.Invoke(state);
        }
    }

    private void EnsureNotUpdating()
    {
        if (_updater is not null)
        {
            throw new DeviceException(DeviceError.Updating);
        }
    }

    private static bool SameButtons(IReadOnlyList<ButtonMapping> actual, IReadOnlyList<ButtonMapping> expected) =>
        expected.All(e => actual.Any(a => a.Slot.Id == e.Slot.Id && a.Action == e.Action));

    // Only "low_freq" is remembered: a restart must never silently leave the mouse in 0-TX.
    private PollingMode LoadMode()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(_settingsPath));
            return json.RootElement.GetProperty("mode").GetString() == "low_freq" ? PollingMode.LowFrequency : PollingMode.Normal;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return PollingMode.Normal;
        }
    }

    private void SaveMode(PollingMode mode)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, mode == PollingMode.LowFrequency ? """{ "mode": "low_freq" }""" : """{ "mode": "normal" }""");
    }

    /// <summary>Defers the platform check so an unsupported OS shows "not found" instead of failing to start.</summary>
    private sealed class LazyNativeProvider : IHidProvider
    {
        private readonly Lazy<IHidProvider> _native = new(Endpoint.NativeProvider);

        public IReadOnlyList<HidInfo> Enumerate() => _native.Value.Enumerate();

        public IHidDevice Open(HidInfo info, bool write) => _native.Value.Open(info, write);
    }
}
