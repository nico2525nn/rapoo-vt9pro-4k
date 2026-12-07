using System.Buffers.Binary;
using RapooControl.Device;

namespace RapooControl.Tests;

[TestFixture]
public sealed class ProtocolTests
{
    // Read-only dump of the user's VT9 Pro 4K (0x1211) on RTX5050.
    private static readonly byte[] LiveLod = [0x02, 0x00, 0x01, 0x00];
    private static readonly byte[] LiveSensor = [0x08, 0x08, 0x0A, 0x03, 0x00, 0x00, 0x01, 0x00];
    private static readonly byte[] LiveButtons =
    [
        0x03, 0x00, 0x01, 0x00, 0x03, 0x00, 0x04, 0x00, 0x03, 0x00, 0x02, 0x00, 0x07, 0x00, 0x00, 0x00,
        0x07, 0x00, 0x00, 0x00, 0x03, 0x00, 0x10, 0x00, 0x03, 0x00, 0x08, 0x00, 0x07, 0x00, 0x08, 0x00,
        0x07, 0x00, 0x08, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0x00, 0x00, 0x00,
    ];

    [Test]
    public void LiveDump_Decodes()
    {
        Assert.That(Protocol.DecodeSensor(LiveLod, LiveSensor, Opcodes.GenA),
            Is.EqualTo(new SensorConfig(1, false, 3, 3, 10, false, false, 0, false, true)));
        var types = Protocol.DecodeButtons(LiveButtons).ToDictionary(m => m.Slot.Id, m => m.Action.Type);
        Assert.That(types, Is.EquivalentTo(new Dictionary<int, string>
        {
            [0] = "left_click", [1] = "right_click", [2] = "middle_click", [5] = "disabled", [6] = "disabled",
            [7] = "forward", [8] = "back", [11] = "wheel_default", [12] = "wheel_default", [13] = "disabled",
        }));
    }

    [Test]
    public void SensorEncode_RewritesOnlyChangedFieldsAndValidatesFirst()
    {
        var sensor = (byte[])LiveSensor.Clone();
        sensor[7] = 0x5A; // unknown vendor byte
        var current = Protocol.DecodeSensor(LiveLod, sensor, Opcodes.GenA);
        var (lod, next) = Protocol.EncodeSensor(LiveLod, sensor, current with { SleepMinutes = 30, Ripple = true }, Opcodes.GenA);
        Assert.Multiple(() =>
        {
            Assert.That(lod, Is.EqualTo(LiveLod));
            Assert.That(next, Is.EqualTo(new byte[] { 0x08, 0x08, 30, 0x02, 0x00, 0x00, 0x01, 0x5A }));
            Assert.That(() => Protocol.EncodeSensor(LiveLod, sensor, current with { SleepMinutes = 0 }, Opcodes.GenA),
                Throws.TypeOf<DeviceException>().With.Property(nameof(DeviceException.Error)).EqualTo(DeviceError.Invalid));
            Assert.That(() => Protocol.EncodeSensor(LiveLod, sensor, current with { PressDebounce = 7 }, Opcodes.GenA), Throws.TypeOf<DeviceException>());
            Assert.That(Protocol.EncodeDebounce(32, Opcodes.GenB), Is.EqualTo(34));
        });
    }

    [Test]
    public void DpiEncode_KeepsUnchangedSentinelSlots()
    {
        var x = new byte[24];
        var y = new byte[24];
        for (var i = 0; i < 7; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(x.AsSpan(i * 2), (ushort)(i < 4 ? 400 * (i + 1) : 0xFFFF));
            BinaryPrimitives.WriteUInt16LittleEndian(y.AsSpan(i * 2), (ushort)(i < 4 ? 400 * (i + 1) : 0xFFFF));
        }
        (x[14], x[16]) = (3, 1);
        var current = Protocol.DecodeDpi(x, y);
        Assert.That(current.Stages[5], Is.EqualTo(new DpiStage(6, 800, 800)));

        var desired = (current with { Stages = current.Stages.Select(s => s.Index == 1 ? s with { X = 1234 } : s).ToArray() }).Normalized();
        var (nextX, nextY) = Protocol.EncodeDpi(x, y, desired);
        Assert.Multiple(() =>
        {
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(nextX), Is.EqualTo(1250));
            Assert.That(nextX[8..14], Is.All.EqualTo(0xFF), "hidden sentinel slots must survive");
            Assert.That(nextY[8..14], Is.All.EqualTo(0xFF));
            Assert.That(Protocol.DecodeDpi([.. nextX, .. x[16..]], nextY), Is.EqualTo(desired));
        });
    }

    [Test]
    public void ButtonActions_RoundTripAndGuardLeftClick()
    {
        var shortcut = ButtonAction.Keyboard(KeyModifiers.Ctrl | KeyModifiers.Shift, 0x15);
        Assert.Multiple(() =>
        {
            Assert.That(shortcut.ToArray(), Is.EqualTo(new byte[] { 0x02, 0x00, 0x03, 0x15 }));
            Assert.That(shortcut.LabelJa, Is.EqualTo("Ctrl + Shift + R"));
            Assert.That(new ButtonAction(0x05, 0x00, 0x02, 0x00).LabelJa, Is.EqualTo("オンボードマクロ #3"));
            Assert.That(Protocol.Actions.Select(a => a.Raw.Type), Is.EqualTo(Protocol.Actions.Select(a => a.Type)));
        });
        var noLeft = Protocol.DefaultButtons.Select(m => m.Action.IsLeftClick ? m with { Action = ButtonAction.Of("back") } : m).ToArray();
        Assert.That(() => Protocol.ValidateButtons(noLeft),
            Throws.TypeOf<DeviceException>().With.Property(nameof(DeviceException.Error)).EqualTo(DeviceError.MissingLeftClick));
        var leftOnWheel = noLeft.Select(m => m.Slot.Id == 11 ? m with { Action = ButtonAction.Of("left_click") } : m).ToArray();
        Assert.That(() => Protocol.ValidateButtons(leftOnWheel), Throws.TypeOf<DeviceException>(), "a wheel is not clickable");
    }

    [Test]
    public void Notifications_Parse()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Notification.Parse([0xBB, 0, 0, 1, 0, 2, 95, 0]), Is.EqualTo(new Notification.BatteryChanged(new Battery(95, true))));
            Assert.That(Notification.Parse([0xBB, 0, 0, 0, 0, 0, 0, 0]), Is.EqualTo(new Notification.BatteryChanged(null)));
            Assert.That(Notification.Parse([0x06, 1, 2]), Is.TypeOf<Notification.Wake>());
            Assert.That(Notification.Parse([0xBD, 0x02, 0]), Is.Null);
        });
    }

    [Test]
    public void Endpoints_PreferWiredAndRejectIndistinguishableMice()
    {
        HidInfo Info(string path, ushort pid, ushort usage, string physical = "") => new(path, pid, usage, 10, 32, physical);
        var endpoints = Endpoint.Match(
        [
            Info("dongle-col04", 0x1211, 0x0E, "a"), Info("dongle-col05", 0x1211, 0x02, "a"), Info("dongle-col06", 0x1211, 0x02, "a"),
            Info("wired-col04", 0x4411, 0x0E, "b"),
        ], out var ambiguous);
        Assert.Multiple(() =>
        {
            Assert.That(ambiguous, Is.False);
            Assert.That(endpoints.Select(e => e.Command.Path), Is.EqualTo(new[] { "wired-col04", "dongle-col04" }));
            Assert.That(endpoints[1].Report?.Path, Is.EqualTo("dongle-col06"));
        });
        Assert.That(Endpoint.Match([Info("one", 0x1211, 0x0E), Info("two", 0x1211, 0x0E)], out ambiguous), Is.Empty);
        Assert.That(ambiguous, Is.True);
    }
}

[TestFixture]
public sealed class DeviceServiceTests
{
    private string _dir = string.Empty;

    [SetUp]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory("rapoo-test").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_dir, recursive: true);

    private DeviceService Start(VirtualMouse mouse) => new(_dir, mouse);

    private static async Task<Snapshot> Connected(DeviceService service)
    {
        for (var i = 0; i < 100 && service.State.Connection is not Connection.Connected { Battery: not null }; i++)
        {
            await Task.Delay(20);
        }
        return await service.ReadAsync();
    }

    [Test]
    public async Task Writes_AreVerifiedAndBoundToTheGeneration()
    {
        var mouse = new VirtualMouse();
        using var service = Start(mouse);
        var snapshot = await Connected(service);

        var after = await service.SetSensorAsync(snapshot.Generation, snapshot.Sensor with { AngleDeg = -12, GlassMode = true });
        Assert.That(after.Sensor, Is.EqualTo(snapshot.Sensor with { AngleDeg = -12, GlassMode = true }));
        after = await service.SetDpiAsync(snapshot.Generation, snapshot.Dpi with { StageCount = 3, CurrentStage = 2 });
        Assert.That((after.Dpi.StageCount, after.Dpi.CurrentStage), Is.EqualTo((3, 2)));
        after = await service.SetPollingRateAsync(snapshot.Generation, 4000);
        Assert.That(after.PollingRateHz, Is.EqualTo(4000));

        var stale = Assert.ThrowsAsync<DeviceException>(() => service.SetPollingRateAsync(snapshot.Generation + 1, 500));
        Assert.That(stale!.Error, Is.EqualTo(DeviceError.DeviceChanged));

        await service.SetModeAsync(PollingMode.Passive);
        var locked = Assert.ThrowsAsync<DeviceException>(() => service.SetPollingRateAsync(service.Cached?.Generation ?? 0, 500));
        Assert.That(locked!.Error, Is.EqualTo(DeviceError.Locked));
    }

    [Test]
    public async Task Buttons_KeepUntouchedMacrosAndRejectLosingLeftClick()
    {
        var mouse = new VirtualMouse();
        new byte[] { 0x05, 0x00, 0x01, 0x00 }.CopyTo(mouse.Memory, 0x0634); // onboard macro on the DIY button
        using var service = Start(mouse);
        var snapshot = await Connected(service);

        var swapped = snapshot.Buttons.Select(m => m.Slot.Id switch
        {
            0 => m with { Action = ButtonAction.Of("right_click") },
            1 => m with { Action = ButtonAction.Of("left_click") },
            _ => m,
        }).ToArray();
        var after = await service.SetButtonsAsync(snapshot.Generation, swapped);
        Assert.Multiple(() =>
        {
            Assert.That(after.Buttons.First(m => m.Slot.Id == 1).Action.IsLeftClick, Is.True);
            Assert.That(mouse.Memory[0x0634..0x0638], Is.EqualTo(new byte[] { 0x05, 0x00, 0x01, 0x00 }));
        });

        var noLeft = after.Buttons.Select(m => m.Action.IsLeftClick ? m with { Action = ButtonAction.Of("disabled") } : m).ToArray();
        var error = Assert.ThrowsAsync<DeviceException>(() => service.SetButtonsAsync(after.Generation, noLeft));
        Assert.That(error!.Error, Is.EqualTo(DeviceError.MissingLeftClick));
    }

    [Test]
    public async Task LostReplyAfterWrite_IsResultUnknownAndNotResent()
    {
        var mouse = new VirtualMouse();
        using var service = Start(mouse);
        var snapshot = await Connected(service);
        var writes = 0;
        mouse.OnCommand = frame => frame[2] != Opcodes.GenA.Write || ++writes < 0;

        var error = Assert.ThrowsAsync<DeviceException>(() => service.SetPollingRateAsync(snapshot.Generation, 500));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Error, Is.EqualTo(DeviceError.ResultUnknown));
            Assert.That(writes, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FailureAfterFirstBlock_IsPartial()
    {
        var mouse = new VirtualMouse();
        using var service = Start(mouse);
        var snapshot = await Connected(service);
        var writes = 0;
        mouse.OnCommand = frame => frame[2] != Opcodes.GenA.Write || ++writes < 2;

        var error = Assert.ThrowsAsync<DeviceException>(() =>
            service.SetSensorAsync(snapshot.Generation, snapshot.Sensor with { LiftOff = 5, SleepMinutes = 60 }));
        Assert.That(error!.Error, Is.EqualTo(DeviceError.Partial));
    }

    [Test]
    public async Task AsleepMouse_IsReportedAndReadsFail()
    {
        var mouse = new VirtualMouse { Asleep = true };
        using var service = Start(mouse);
        for (var i = 0; i < 100 && service.State.Connection is not Connection.Connected { Asleep: true }; i++)
        {
            await Task.Delay(20);
        }
        Assert.That(service.State.Connection, Is.TypeOf<Connection.Connected>().With.Property("Asleep").True);
        var error = Assert.ThrowsAsync<DeviceException>(service.ReadAsync);
        Assert.That(error!.Error, Is.EqualTo(DeviceError.Asleep));
    }

    [Test]
    public async Task Presets_RoundTripAndReadTheLegacyFormat()
    {
        var mouse = new VirtualMouse();
        using var service = Start(mouse);
        var snapshot = await Connected(service);

        var saved = await service.SavePresetAsync("fps", null);
        await service.SetSensorAsync(snapshot.Generation, snapshot.Sensor with { SleepMinutes = 99 });
        var restored = await service.ApplyPresetAsync(snapshot.Generation, saved.Id);
        Assert.That(restored.Sensor, Is.EqualTo(snapshot.Sensor));

        File.WriteAllText(Path.Combine(_dir, "presets.json"), """
            [{"id":"preset-1","name":"legacy","builtIn":false,"createdAt":"2026-11-20T10:00:00.123456789+09:00","updatedAt":"2026-11-20T10:00:00Z",
              "dpi":{"currentStage":2,"stageCount":2,"independentXY":false,"stages":[{"index":1,"x":400,"y":400,"enabled":true},{"index":2,"x":3200,"y":3200,"enabled":true}]},
              "pollingHz":2000,"protocolGen":1,
              "sensor":{"liftOffLevel":4,"motionSync":false,"pressDebounceStep":1,"releaseDebounceStep":2,"sleepMinutes":20,"rippleControl":true,"linearCorrection":false,"sensorAngleDeg":5,"glassMode":false,"ledLowPowerMode":0},
              "buttons":[{"slot":{"id":0},"action":{"type":"left_click","raw":[3,0,1,0]}}]}]
            """);
        var legacy = (await service.ListPresetsAsync()).Single();
        var error = Assert.ThrowsAsync<DeviceException>(() => service.ApplyPresetAsync(snapshot.Generation, legacy.Id));
        Assert.That(error!.Error, Is.EqualTo(DeviceError.Invalid), "an incomplete button table must be rejected before writing");
        Assert.That(service.Cached!.Sensor, Is.EqualTo(snapshot.Sensor));

        var withoutButtons = File.ReadAllText(Path.Combine(_dir, "presets.json")).Replace("\"buttons\"", "\"ignored\"", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_dir, "presets.json"), withoutButtons);
        var applied = await service.ApplyPresetAsync(snapshot.Generation, legacy.Id);
        Assert.Multiple(() =>
        {
            Assert.That(applied.PollingRateHz, Is.EqualTo(2000));
            Assert.That(applied.Dpi.Stages[1].X, Is.EqualTo(3200));
            Assert.That(applied.Dpi.Stages[6], Is.EqualTo(snapshot.Dpi.Stages[6]), "slots the preset does not list stay as they are");
            Assert.That(applied.Sensor, Is.EqualTo(new SensorConfig(4, false, 1, 2, 20, true, false, 5, false, false)));
        });
    }
}
