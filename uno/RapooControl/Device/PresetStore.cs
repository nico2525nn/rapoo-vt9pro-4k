using System.Text.Json;
using System.Text.Json.Serialization;

namespace RapooControl.Device;

/// <summary>A saved device configuration. The JSON shape is the presets.json format written since v1.0.</summary>
public sealed record Preset(
    string Id,
    string Name,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Preset.DpiJson Dpi,
    int PollingHz,
    int ProtocolGen,
    Preset.SensorJson Sensor,
    IReadOnlyList<Preset.ButtonJson>? Buttons)
{
    public sealed record StageJson(int Index, int X, int Y);

    public sealed record DpiJson(int CurrentStage, int StageCount, IReadOnlyList<StageJson> Stages, IReadOnlyList<StageJson>? AllStages);

    /// <summary>Every field is optional: a missing one keeps the mouse's current value.</summary>
    public sealed record SensorJson(
        int? LiftOffLevel, bool? MotionSync, int? PressDebounceStep, int? ReleaseDebounceStep, int? SleepMinutes,
        bool? RippleControl, bool? LinearCorrection, int? SensorAngleDeg, bool? GlassMode, int? LedLowPowerMode);

    public sealed record SlotJson(int Id);

    public sealed record ActionJson(int[] Raw);

    public sealed record ButtonJson(SlotJson Slot, ActionJson Action);

    /// <summary>Older files listed only the active stages; missing slots keep the device's current value.</summary>
    public DpiConfig ToDpi(DpiConfig current) =>
        new(Dpi.StageCount, Dpi.CurrentStage, Enumerable.Range(0, DpiConfig.Slots)
            .Select(i => (Dpi.AllStages is { Count: DpiConfig.Slots } all ? all : Dpi.Stages).ElementAtOrDefault(i) is { } s
                ? new DpiStage(i + 1, s.X, s.Y)
                : current.Stages[i])
            .ToArray());

    public SensorConfig ToSensor(SensorConfig current) => new(
        Sensor.LiftOffLevel ?? current.LiftOff, Sensor.MotionSync ?? current.MotionSync,
        Sensor.PressDebounceStep ?? current.PressDebounce, Sensor.ReleaseDebounceStep ?? current.ReleaseDebounce,
        Sensor.SleepMinutes ?? current.SleepMinutes, Sensor.RippleControl ?? current.Ripple,
        Sensor.LinearCorrection ?? current.LinearCorrection, Sensor.SensorAngleDeg ?? current.AngleDeg,
        Sensor.GlassMode ?? current.GlassMode, Sensor.LedLowPowerMode is { } led ? led != 0 : current.LedLowPower);

    /// <summary>Null when the preset has no button table.</summary>
    public IReadOnlyList<ButtonMapping>? ToButtons() => Buttons is not { Count: > 0 } buttons ? null :
        Protocol.Buttons.Select(slot => new ButtonMapping(slot,
            buttons.FirstOrDefault(b => b.Slot.Id == slot.Id)?.Action.Raw is { Length: 4 } raw
                ? ButtonAction.From(raw.Select(b => (byte)b).ToArray())
                : throw new DeviceException(DeviceError.Invalid, $"button {slot.Id}"))).ToArray();

    public static Preset From(Snapshot snapshot, string name, string? description, DateTimeOffset now)
    {
        var stages = snapshot.Dpi.Stages.Select(s => new StageJson(s.Index, s.X, s.Y)).ToArray();
        var sensor = snapshot.Sensor;
        return new Preset(
            $"preset-{now.ToUnixTimeMilliseconds()}", name, description, now, now,
            new DpiJson(snapshot.Dpi.CurrentStage, snapshot.Dpi.StageCount, stages[..snapshot.Dpi.StageCount], stages),
            snapshot.PollingRateHz, snapshot.Opcodes.Gen,
            new SensorJson(sensor.LiftOff, sensor.MotionSync, sensor.PressDebounce, sensor.ReleaseDebounce, sensor.SleepMinutes,
                sensor.Ripple, sensor.LinearCorrection, sensor.AngleDeg, sensor.GlassMode, sensor.LedLowPower ? 1 : 0),
            snapshot.Buttons.Select(b => new ButtonJson(new SlotJson(b.Slot.Id), new ActionJson([.. b.Action.ToArray().Select(x => (int)x)]))).ToArray());
    }
}

/// <summary>Reads presets.json on every call and replaces it atomically; the device thread is the only writer.</summary>
public sealed class PresetStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "presets.json");

    public IReadOnlyList<Preset> List() => Load().OrderByDescending(p => p.UpdatedAt).ToArray();

    public Preset Get(string id) => Load().FirstOrDefault(p => p.Id == id)
        ?? throw new DeviceException(DeviceError.Invalid, "preset not found");

    public void Save(Preset preset) => Store(Load().Where(p => p.Id != preset.Id).Append(preset).ToArray());

    public void Delete(string id) => Store(Load().Where(p => p.Id != id).ToArray());

    private List<Preset> Load() => File.Exists(_path)
        ? JsonSerializer.Deserialize(File.ReadAllText(_path), PresetJson.Default.ListPreset) ?? []
        : [];

    private void Store(IReadOnlyList<Preset> presets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(presets.OrderBy(p => p.CreatedAt).ToList(), PresetJson.Default.ListPreset));
        File.Move(temporary, _path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(List<Preset>))]
internal sealed partial class PresetJson : JsonSerializerContext;
