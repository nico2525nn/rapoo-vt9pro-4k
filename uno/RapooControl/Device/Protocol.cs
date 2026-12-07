using System.Buffers.Binary;
using System.Globalization;

namespace RapooControl.Device;

/// <summary>Why a device operation failed. Every failure carries exactly one.</summary>
public enum DeviceError
{
    NotFound,
    Asleep,
    Busy,
    Permission,
    Ambiguous,
    DeviceChanged,
    ResultUnknown,
    Partial,
    Locked,
    Updating,
    MissingLeftClick,
    VerifyFailed,
    Invalid,
    Io,
}

public sealed class DeviceException(DeviceError error, string? detail = null)
    : Exception(detail is null ? Describe(error) : $"{Describe(error)} ({detail})")
{
    public DeviceError Error { get; } = error;

    /// <summary>Japanese source text; LocalizationService translates it.</summary>
    public static string Describe(DeviceError error) => error switch
    {
        DeviceError.NotFound => "マウスが接続されていません。レシーバーまたは USB ケーブルを確認してください。",
        DeviceError.Asleep => "マウスがスリープ中です。マウスを動かして復帰させてください。",
        DeviceError.Busy => "別のアプリがマウスを使用中です。公式ソフトなどを終了してから再試行してください。",
        DeviceError.Permission => OperatingSystem.IsLinux()
            ? "hidraw へのアクセス権限がありません。「設定」の udev 設定を確認してください。"
            : "HID デバイスへのアクセス権限がありません。",
        DeviceError.Ambiguous => "同型のマウスが複数接続されています。1台だけ接続して再試行してください。",
        DeviceError.DeviceChanged => "接続先が変わりました。設定を再読み込みしてください。",
        DeviceError.ResultUnknown => "コマンドは送信されましたが、結果を確認できませんでした。設定を再読み込みしてください。",
        DeviceError.Partial => "設定の一部だけが書き込まれました。設定を再読み込みしてください。",
        DeviceError.Locked => "0-TX モード中です。変更するには「設定」で通常に戻してください。",
        DeviceError.Updating => "ファームウェア更新中です。",
        DeviceError.MissingLeftClick => "操作不能を防ぐため、少なくとも1つの物理ボタンに「左クリック」を残す必要があります。先に別のボタンへ左クリックを割り当ててください。",
        DeviceError.VerifyFailed => "設定の反映を確認できませんでした。設定を再読み込みしてください。",
        DeviceError.Invalid => "設定値が範囲外です。",
        DeviceError.Io => "デバイス通信エラー",
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
    };
}

public enum Link
{
    Wired,
    Wireless,
}

/// <summary>Firmware-generation command set. Gen 1 stores debounce as a step, Gen 2 in milliseconds.</summary>
public sealed record Opcodes(int Gen, byte Dongle, byte Mouse, byte Read, byte Write, byte Battery, byte Reset, byte[] ResetMagic)
{
    public static readonly Opcodes GenA = new(1, 0xA3, 0xA3, 0xA4, 0xA5, 0xAA, 0xAD, [0x52, 0x3D]);
    public static readonly Opcodes GenB = new(2, 0xB1, 0xB3, 0xB4, 0xB5, 0xBA, 0xD0, []);

    public Opcodes Alternate() => Gen == 1 ? GenB : GenA;
}

public sealed record Model(string Name, ushort ProductId, Link Link, Opcodes Opcodes, string ReportCollection, int ReportLength, int MaxRateHz, int Priority)
{
    public byte Target => Link == Link.Wired ? (byte)0xFF : (byte)0xA5;

    public TimeSpan StepDelay => TimeSpan.FromMilliseconds(Link == Link.Wired ? 5 : 35);

    public static readonly Model[] All =
    [
        new("Rapoo VT9 Pro 4K", 0x4411, Link.Wired, Opcodes.GenA, "col06", 10, 1000, 20),
        new("Rapoo VT9 Pro 4K", 0x1211, Link.Wireless, Opcodes.GenA, "col06", 10, 4000, 10),
        new("Rapoo VT9 Pro 4K (Rev B)", 0x4427, Link.Wired, Opcodes.GenB, "col05", 7, 1000, 19),
        new("Rapoo VT9 Pro 4K (Rev B)", 0x1227, Link.Wireless, Opcodes.GenB, "col05", 7, 4000, 9),
    ];
}

public sealed record Battery(int Percent, bool Charging);

public sealed record Firmware(string? Mouse, string? Dongle);

public sealed record DpiStage(int Index, int X, int Y);

/// <summary>All seven onboard slots; only the first <see cref="StageCount"/> are active.</summary>
public sealed record DpiConfig(int StageCount, int CurrentStage, IReadOnlyList<DpiStage> Stages)
{
    public const int Slots = 7;
    public const int MinDpi = 50;
    public const int MaxDpi = 26000;

    public static int Normalize(int dpi) => Math.Clamp((int)Math.Round(dpi / 50.0, MidpointRounding.AwayFromZero) * 50, MinDpi, MaxDpi);

    public DpiConfig Normalized()
    {
        if (StageCount is < 1 or > Slots || Stages.Count != Slots)
        {
            throw new DeviceException(DeviceError.Invalid, $"DPI stages {Stages.Count}, count {StageCount}");
        }
        return this with
        {
            CurrentStage = CurrentStage >= 1 && CurrentStage <= StageCount ? CurrentStage : 1,
            Stages = Stages.Select((s, i) => new DpiStage(i + 1, Normalize(s.X), Normalize(s.Y))).ToArray(),
        };
    }

    public bool Equals(DpiConfig? other) =>
        other is not null && StageCount == other.StageCount && CurrentStage == other.CurrentStage &&
        Stages.SequenceEqual(other.Stages);

    public override int GetHashCode() => HashCode.Combine(StageCount, CurrentStage, Stages.Count);
}

/// <summary>Debounce is a step index (0..6) on Gen 1 and milliseconds (0..32) on Gen 2.</summary>
public sealed record SensorConfig(
    int LiftOff,
    bool MotionSync,
    int PressDebounce,
    int ReleaseDebounce,
    int SleepMinutes,
    bool Ripple,
    bool LinearCorrection,
    int AngleDeg,
    bool GlassMode,
    bool LedLowPower);

public readonly record struct ButtonAction(byte B0, byte B1, byte B2, byte B3)
{
    public static ButtonAction Of(string type) => Protocol.Actions.First(a => a.Type == type).Raw;

    public static ButtonAction Keyboard(KeyModifiers modifiers, byte key) => new(0x02, 0x00, (byte)modifiers, key);

    public Protocol.ActionInfo? Fixed
    {
        get
        {
            var self = this;
            return Protocol.Actions.FirstOrDefault(a => a.Raw == self);
        }
    }

    public string Type => Fixed?.Type ?? B0 switch
    {
        0x02 => "keyboard",
        0x00 when B1 == 0 && B2 == 0 && B3 == 0 => "disabled",
        _ => "unknown",
    };

    public bool IsLeftClick => Type == "left_click";

    public KeyModifiers Modifiers => B0 == 0x02 ? (KeyModifiers)((B2 | (B2 >> 4)) & 0x0F) : KeyModifiers.None;

    public byte Key => B0 == 0x02 ? B3 : (byte)0;

    public string LabelJa => Type switch
    {
        "keyboard" => Protocol.KeyCombo(Modifiers, Key),
        "disabled" => "無効",
        "unknown" when B0 == 0x05 => $"オンボードマクロ #{B2 + 1}",
        "unknown" => $"カスタム ({B0:X2} {B1:X2} {B2:X2} {B3:X2})",
        _ => Fixed!.Ja,
    };

    public byte[] ToArray() => [B0, B1, B2, B3];

    public static ButtonAction From(ReadOnlySpan<byte> raw) => new(raw[0], raw[1], raw[2], raw[3]);
}

[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Ctrl = 0x01,
    Shift = 0x02,
    Alt = 0x04,
    Win = 0x08,
}

public sealed record ButtonSlot(int Id, string NameJa, string NameEn, ushort Address, string DefaultType, bool Clickable);

public sealed record ButtonMapping(ButtonSlot Slot, ButtonAction Action);

public sealed record Snapshot(
    long Generation,
    Model Model,
    Opcodes Opcodes,
    Battery Battery,
    Firmware? Firmware,
    int PollingRateHz,
    DpiConfig Dpi,
    SensorConfig Sensor,
    IReadOnlyList<ButtonMapping> Buttons);

/// <summary>What a write should change; null fields are left alone.</summary>
/// <summary>
/// What a write should change; null fields are left alone. With <paramref name="SensorBasis"/> only the sensor
/// fields that differ from it are sent, so values changed elsewhere since the page loaded are kept.
/// </summary>
public sealed record Changes(
    int? PollingRateHz = null,
    DpiConfig? Dpi = null,
    SensorConfig? Sensor = null,
    IReadOnlyList<ButtonMapping>? Buttons = null,
    SensorConfig? SensorBasis = null)
{
    public bool TouchesSettings => PollingRateHz is not null || Dpi is not null || Sensor is not null;

    /// <summary>Throws before any I/O so an invalid request is never half applied.</summary>
    public void Validate(Model model, Opcodes ops)
    {
        if (PollingRateHz is { } hz && (hz > model.MaxRateHz || Protocol.EncodePollingRate(hz) == 0))
        {
            throw new DeviceException(DeviceError.Invalid, $"{hz} Hz > {model.MaxRateHz} Hz");
        }
        _ = Dpi?.Normalized();
        if (Buttons is { } buttons)
        {
            Protocol.ValidateButtons(buttons);
        }
    }

    public bool IsAppliedTo(Snapshot snapshot) =>
        (PollingRateHz is not { } hz || snapshot.PollingRateHz == hz) &&
        (Dpi is null || snapshot.Dpi == Dpi.Normalized()) &&
        (Sensor is null || snapshot.Sensor == Protocol.Merge(snapshot.Sensor, Sensor, SensorBasis ?? Sensor)) &&
        (Buttons is null || Buttons.All(b => snapshot.Buttons.Any(a => a.Slot.Id == b.Slot.Id && a.Action == b.Action)));
}

/// <summary>Pure frame builders, decoders, and the static catalog of the VT9 Pro 4K vendor protocol.</summary>
public static class Protocol
{
    public const ushort VendorId = 0x24AE;
    public const byte ReportId = 0xBA;
    public const int PacketLength = 32;
    public const byte StatusUnsupported = 0x00;
    public const byte StatusOk = 0x01;
    public const byte StatusPending = 0x02;

    public const ushort AddrButtons = 0x0600;
    public const int ButtonTableLength = 56;

    public static readonly int[] PollingRates = [125, 250, 500, 1000, 2000, 4000];

    private static readonly (int Hz, byte Code)[] PollingCodes =
        [(125, 0x08), (250, 0x04), (500, 0x02), (1000, 0x01), (2000, 0x84), (4000, 0x82), (8000, 0x81)];

    /// <summary>Gen 1 debounce raw bytes in 0.5 ms units, indexed by step.</summary>
    public static readonly (byte Raw, string Label)[] DebounceSteps =
        [(0x01, "0.5 ms"), (0x02, "1 ms"), (0x04, "2 ms"), (0x08, "4 ms"), (0x10, "8 ms"), (0x18, "12 ms"), (0x20, "16 ms")];

    public sealed record ActionInfo(string Type, ButtonAction Raw, string Ja, string En);

    public static readonly ActionInfo[] Actions =
    [
        new("left_click", new(0x03, 0x00, 0x01, 0x00), "マウス · 左クリック", "Mouse · Left Click"),
        new("right_click", new(0x03, 0x00, 0x02, 0x00), "マウス · 右クリック", "Mouse · Right Click"),
        new("middle_click", new(0x03, 0x00, 0x04, 0x00), "マウス · ミドルクリック", "Mouse · Middle Click"),
        new("forward", new(0x03, 0x00, 0x10, 0x00), "マウス · 進む", "Mouse · Forward"),
        new("back", new(0x03, 0x00, 0x08, 0x00), "マウス · 戻る", "Mouse · Back"),
        new("wheel_default", new(0xFF, 0xFF, 0xFF, 0xFF), "マウス · 標準スクロール", "Mouse · Standard scroll"),
        new("fire_triple", new(0x03, 0x00, 0x01, 0x01), "マウス · 左クリック 3 連射", "Mouse · Triple left click"),
        new("dpi_plus", new(0x08, 0x00, 0x05, 0x00), "DPI · 段階を上げる", "DPI · Raise stage"),
        new("dpi_minus", new(0x08, 0x00, 0x06, 0x00), "DPI · 段階を下げる", "DPI · Lower stage"),
        new("dpi_cycle", new(0x08, 0x00, 0x03, 0x00), "DPI · ループ切替", "DPI · Cycle"),
        new("sniper_dpi", new(0x09, 0x00, 0x01, 0x00), "DPI · 押下中は低 DPI", "DPI · Low DPI while held"),
        new("profile_switch", new(0x09, 0x00, 0x03, 0x00), "本体 · オンボード設定切替", "Hardware · Onboard profile switch"),
        new("polling_switch", new(0x0A, 0x00, 0x01, 0x00), "本体 · ポーリングレート切替", "Hardware · Polling rate switch"),
        new("receiver_switch", new(0x0A, 0x00, 0x00, 0x00), "本体 · レシーバー切替", "Hardware · Receiver switch"),
        new("media_play_pause", new(0x04, 0x00, 0x00, 0xCD), "メディア · 再生 / 一時停止", "Media · Play / Pause"),
        new("media_stop", new(0x04, 0x00, 0x00, 0xB7), "メディア · 停止", "Media · Stop"),
        new("media_prev", new(0x04, 0x00, 0x00, 0xB6), "メディア · 前の曲", "Media · Previous track"),
        new("media_next", new(0x04, 0x00, 0x00, 0xB5), "メディア · 次の曲", "Media · Next track"),
        new("media_vol_up", new(0x04, 0x00, 0x00, 0xE9), "メディア · 音量アップ", "Media · Volume up"),
        new("media_vol_down", new(0x04, 0x00, 0x00, 0xEA), "メディア · 音量ダウン", "Media · Volume down"),
        new("media_mute", new(0x04, 0x00, 0x00, 0xE2), "メディア · ミュート", "Media · Mute"),
        new("media_player", new(0x04, 0x00, 0x01, 0x83), "アプリ · メディアプレーヤー", "App · Media player"),
        new("app_mail", new(0x04, 0x00, 0x01, 0x8A), "アプリ · メール", "App · Mail"),
        new("app_calculator", new(0x04, 0x00, 0x01, 0x92), "アプリ · 電卓", "App · Calculator"),
        new("app_explorer", new(0x04, 0x00, 0x01, 0x94), "アプリ · エクスプローラー", "App · File Explorer"),
        new("disabled", new(0x07, 0x00, 0x00, 0x00), "無効", "Disabled"),
    ];

    /// <summary>Physical buttons in UI order; ids match the official layout file.</summary>
    public static readonly ButtonSlot[] Buttons =
    [
        new(0, "左クリック", "Left Click", 0x0600, "left_click", true),
        new(1, "右クリック", "Right Click", 0x0608, "right_click", true),
        new(2, "ミドルボタン (ホイール押込)", "Middle Click", 0x0604, "middle_click", true),
        new(7, "進む (サイド前)", "Forward", 0x0614, "forward", true),
        new(8, "戻る (サイド後)", "Back", 0x0618, "back", true),
        new(5, "DPI + ボタン", "DPI+", 0x060C, "dpi_plus", true),
        new(6, "DPI - ボタン", "DPI-", 0x0610, "dpi_minus", true),
        new(11, "ホイール上スクロール", "Scroll Up", 0x0624, "wheel_default", false),
        new(12, "ホイール下スクロール", "Scroll Down", 0x0628, "wheel_default", false),
        new(13, "底面 DIY ボタン", "Bottom DIY Button", 0x0634, "receiver_switch", true),
    ];

    public static readonly (byte Code, string Name)[] Keys = BuildKeys();

    public static IReadOnlyList<ButtonMapping> DefaultButtons =>
        Buttons.Select(slot => new ButtonMapping(slot, ButtonAction.Of(slot.DefaultType))).ToArray();

    // ---- frames ----

    public static byte[] Command(Model model, byte opcode, ReadOnlySpan<byte> payload = default) =>
        Frame(model.Target, opcode, payload);

    public static byte[] Frame(byte target, byte opcode, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[PacketLength];
        frame[0] = ReportId;
        frame[1] = target;
        frame[2] = opcode;
        payload.CopyTo(frame.AsSpan(3));
        return frame;
    }

    public static byte[] MemoryArgs(ushort address, int count, ReadOnlySpan<byte> data = default)
    {
        var args = new byte[5 + data.Length];
        args[0] = (byte)count;
        BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(1), address);
        data.CopyTo(args.AsSpan(5));
        return args;
    }

    /// <summary>Windows strips the report id from GET_REPORT, hidraw keeps it.</summary>
    public static ReadOnlySpan<byte> Normalize(ReadOnlySpan<byte> raw) =>
        raw.Length > 0 && raw[0] == ReportId ? raw[1..] : raw;

    // ---- decoders ----

    public static Battery? ParseBattery(ReadOnlySpan<byte> resp) => resp[0] switch
    {
        StatusOk => new Battery(Math.Min((int)resp[2], 100), resp[1] > 1),
        StatusPending => null,
        _ => throw new DeviceException(DeviceError.Io, $"battery status {resp[0]:X2}"),
    };

    public static string ParseFirmware(ReadOnlySpan<byte> resp)
    {
        static bool Bcd(byte b) => b >> 4 <= 9 && (b & 0x0F) <= 9;
        static int FromBcd(byte b) => (b >> 4) * 10 + (b & 0x0F);
        var raw = resp[2] > 0 && resp[3] == 0 && resp[4] == 0 && Bcd(resp[1]) && Bcd(resp[2])
            ? (uint)(FromBcd(resp[2]) * 100 + FromBcd(resp[1]))
            : BinaryPrimitives.ReadUInt32LittleEndian(resp[1..]);
        return raw == 0 ? "unknown" : $"{raw / 100}.{raw % 100:D2}";
    }

    public static int DecodePollingRate(byte code) => PollingCodes.FirstOrDefault(p => p.Code == code).Hz;

    public static byte EncodePollingRate(int hz) =>
        PollingCodes.FirstOrDefault(p => p.Hz == hz) is { Code: not 0 } p
            ? p.Code
            : throw new DeviceException(DeviceError.Invalid, $"{hz} Hz");

    // ---- settings image: 0x0880..0x08DF ----

    public const ushort ImageBase = 0x0880;
    public const int ImageLength = 0x60;

    /// <summary>The two ranges the image is read from: 0x0880..0x089B and 0x08C0..0x08D7.</summary>
    public static readonly (int Offset, int Length)[] ImageReads = [(0x00, 0x1C), (0x40, 0x18)];

    private const int Polling = 0x00, LiftOff = 0x04, DpiX = 0x08, Stage = 0x18, Sensor = 0x40, DpiY = 0x48;

    /// <summary>Writable blocks, in the order the official tool writes them.</summary>
    public static readonly (int Offset, int Length)[] Segments = [(Polling, 4), (DpiX, 16), (DpiY, 16), (Stage, 4), (LiftOff, 4), (Sensor, 8)];

    public static (int PollingRateHz, DpiConfig Dpi, SensorConfig Sensor) DecodeSettings(byte[] image, Opcodes ops) =>
        (DecodePollingRate(image[Polling]), DecodeDpi(image), DecodeSensor(image, ops));

    /// <summary>Applies the changes to a copy of the image. Fields that do not change keep their raw bytes.</summary>
    public static byte[] EncodeSettings(byte[] image, Changes changes, Model model, Opcodes ops)
    {
        var next = (byte[])image.Clone();
        if (changes.PollingRateHz is { } hz)
        {
            next[Polling] = EncodePollingRate(hz);
            next[Polling + 2] = model.Link == Link.Wired ? next[Polling] : next[Polling + 2];
        }
        if (changes.Dpi is { } dpi)
        {
            EncodeDpi(next, dpi.Normalized());
        }
        if (changes.Sensor is { } sensor)
        {
            var current = DecodeSensor(next, ops);
            EncodeSensor(next, Merge(current, sensor, changes.SensorBasis ?? current), current, ops);
        }
        return next;
    }

    private static DpiConfig DecodeDpi(byte[] image)
    {
        var count = image[DpiX + 14] + 1 is var c and >= 1 and <= DpiConfig.Slots ? c : DpiConfig.Slots;
        var current = image[Stage] + 1 is var s && s >= 1 && s <= count ? s : 1;
        var stages = new DpiStage[DpiConfig.Slots];
        for (var i = 0; i < stages.Length; i++)
        {
            var x = (int)BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(DpiX + i * 2));
            x = x is 0 or 0xFFFF ? 800 : x;
            var y = (int)BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(DpiY + i * 2));
            stages[i] = new DpiStage(i + 1, x, y is >= DpiConfig.MinDpi and <= DpiConfig.MaxDpi ? y : x);
        }
        return new DpiConfig(count, current, stages);
    }

    /// <summary>Overwrites only the slots whose decoded value differs, so vendor sentinels in unchanged slots survive.</summary>
    private static void EncodeDpi(byte[] image, DpiConfig desired)
    {
        var current = DecodeDpi(image);
        // Active slots are always written: an unset slot (0xFFFF) decodes as 800 and must not stay unset once enabled.
        foreach (var stage in desired.Stages.Where(stage => stage.Index <= desired.StageCount || stage != current.Stages[stage.Index - 1]))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(DpiX + (stage.Index - 1) * 2), (ushort)stage.X);
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(DpiY + (stage.Index - 1) * 2), (ushort)stage.Y);
        }
        image[DpiX + 14] = image[DpiY + 14] = (byte)(desired.StageCount - 1);
        image[DpiX + 15] = image[DpiY + 15] = 0;
        image[Stage] = (byte)(desired.CurrentStage - 1);
    }

    public static int DecodeDebounce(byte raw, Opcodes ops)
    {
        if (ops.Gen == 2)
        {
            return Math.Max(raw - 2, 0);
        }
        var best = 0;
        for (var i = 1; i < DebounceSteps.Length; i++)
        {
            best = Math.Abs(raw - DebounceSteps[i].Raw) < Math.Abs(raw - DebounceSteps[best].Raw) ? i : best;
        }
        return best;
    }

    public static byte EncodeDebounce(int value, Opcodes ops) => ops.Gen == 2
        ? value is >= 0 and <= 32 ? (byte)(value + 2) : throw new DeviceException(DeviceError.Invalid, $"debounce {value} ms")
        : value >= 0 && value < DebounceSteps.Length ? DebounceSteps[value].Raw : throw new DeviceException(DeviceError.Invalid, $"debounce step {value}");

    private static SensorConfig DecodeSensor(byte[] image, Opcodes ops) => new(
        LiftOff: Math.Clamp(image[LiftOff] - 1, 0, 10),
        MotionSync: image[LiftOff + 1] != 0,
        PressDebounce: DecodeDebounce(image[Sensor], ops),
        ReleaseDebounce: DecodeDebounce(image[Sensor + 1], ops),
        SleepMinutes: image[Sensor + 2],
        Ripple: (image[Sensor + 3] & 0x01) == 0,
        LinearCorrection: (image[Sensor + 3] & 0x02) == 0,
        AngleDeg: Math.Clamp((int)(sbyte)image[Sensor + 4], -30, 30),
        GlassMode: image[Sensor + 5] != 0,
        LedLowPower: image[Sensor + 6] != 0);

    /// <summary><paramref name="onto"/> with every field that differs between <paramref name="desired"/> and <paramref name="basis"/>.</summary>
    public static SensorConfig Merge(SensorConfig onto, SensorConfig desired, SensorConfig basis) => new(
        desired.LiftOff != basis.LiftOff ? desired.LiftOff : onto.LiftOff,
        desired.MotionSync != basis.MotionSync ? desired.MotionSync : onto.MotionSync,
        desired.PressDebounce != basis.PressDebounce ? desired.PressDebounce : onto.PressDebounce,
        desired.ReleaseDebounce != basis.ReleaseDebounce ? desired.ReleaseDebounce : onto.ReleaseDebounce,
        desired.SleepMinutes != basis.SleepMinutes ? desired.SleepMinutes : onto.SleepMinutes,
        desired.Ripple != basis.Ripple ? desired.Ripple : onto.Ripple,
        desired.LinearCorrection != basis.LinearCorrection ? desired.LinearCorrection : onto.LinearCorrection,
        desired.AngleDeg != basis.AngleDeg ? desired.AngleDeg : onto.AngleDeg,
        desired.GlassMode != basis.GlassMode ? desired.GlassMode : onto.GlassMode,
        desired.LedLowPower != basis.LedLowPower ? desired.LedLowPower : onto.LedLowPower);

    /// <summary>Writes and range-checks only the fields that change, so an odd value already on the mouse never blocks an edit.</summary>
    private static void EncodeSensor(byte[] image, SensorConfig d, SensorConfig c, Opcodes ops)
    {
        void Put(int offset, bool changed, Func<int> value) => image[offset] = changed ? (byte)value() : image[offset];
        Put(LiftOff, d.LiftOff != c.LiftOff, () => Checked(d.LiftOff, 0, 10) + 1);
        Put(LiftOff + 1, d.MotionSync != c.MotionSync, () => Bit(d.MotionSync));
        Put(Sensor, d.PressDebounce != c.PressDebounce, () => EncodeDebounce(d.PressDebounce, ops));
        Put(Sensor + 1, d.ReleaseDebounce != c.ReleaseDebounce, () => EncodeDebounce(d.ReleaseDebounce, ops));
        Put(Sensor + 2, d.SleepMinutes != c.SleepMinutes, () => Checked(d.SleepMinutes, 2, 120));
        Put(Sensor + 3, (d.Ripple, d.LinearCorrection) != (c.Ripple, c.LinearCorrection), () => (1 - Bit(d.Ripple)) | (2 - 2 * Bit(d.LinearCorrection)));
        Put(Sensor + 4, d.AngleDeg != c.AngleDeg, () => (sbyte)Checked(d.AngleDeg, -30, 30));
        Put(Sensor + 5, d.GlassMode != c.GlassMode, () => Bit(d.GlassMode));
        Put(Sensor + 6, d.LedLowPower != c.LedLowPower, () => Bit(d.LedLowPower));
    }

    private static int Checked(int value, int min, int max) =>
        value >= min && value <= max ? value : throw new DeviceException(DeviceError.Invalid, $"{value} not in {min}..{max}");

    private static int Bit(bool value) => value ? 1 : 0;

    public static IReadOnlyList<ButtonMapping> DecodeButtons(ReadOnlySpan<byte> table)
    {
        var result = new ButtonMapping[Buttons.Length];
        for (var i = 0; i < Buttons.Length; i++)
        {
            result[i] = new ButtonMapping(Buttons[i], ButtonAction.From(table[(Buttons[i].Address - AddrButtons)..]));
        }
        return result;
    }

    /// <summary>A table must keep Left Click on a clickable button and cover every slot once.</summary>
    public static void ValidateButtons(IReadOnlyList<ButtonMapping> table)
    {
        if (table.Count != Buttons.Length || table.Select(m => m.Slot.Id).Distinct().Count() != Buttons.Length ||
            table.Any(m => Buttons.All(slot => slot.Id != m.Slot.Id)))
        {
            throw new DeviceException(DeviceError.Invalid, "button table");
        }
        if (!table.Any(m => m.Action.IsLeftClick && Buttons.First(s => s.Id == m.Slot.Id).Clickable))
        {
            throw new DeviceException(DeviceError.MissingLeftClick);
        }
    }

    public static string KeyCombo(KeyModifiers modifiers, byte key)
    {
        var parts = new[] { KeyModifiers.Ctrl, KeyModifiers.Shift, KeyModifiers.Alt, KeyModifiers.Win }
            .Where(m => modifiers.HasFlag(m)).Select(m => m.ToString()).ToList();
        if (key != 0)
        {
            parts.Add(KeyName(key));
        }
        return parts.Count == 0 ? "キー入力なし" : string.Join(" + ", parts);
    }

    public static string KeyName(byte code) =>
        Keys.FirstOrDefault(k => k.Code == code).Name ?? $"0x{code:X2}";

    private static (byte, string)[] BuildKeys()
    {
        var keys = new List<(byte, string)>();
        for (var i = 0; i < 26; i++) { keys.Add(((byte)(0x04 + i), ((char)('A' + i)).ToString())); }
        for (var i = 0; i < 10; i++) { keys.Add(((byte)(0x1E + i), ((i + 1) % 10).ToString(CultureInfo.InvariantCulture))); }
        keys.AddRange(new (byte, string)[] { (0x28, "Enter"), (0x29, "Esc"), (0x2A, "Backspace"), (0x2B, "Tab"), (0x2C, "Space"),
            (0x2D, "-"), (0x2E, "="), (0x2F, "["), (0x30, "]"), (0x31, "\\"), (0x33, ";"), (0x34, "'"),
            (0x35, "`"), (0x36, ","), (0x37, "."), (0x38, "/"), (0x39, "CapsLock") });
        for (var i = 0; i < 12; i++) { keys.Add(((byte)(0x3A + i), $"F{i + 1}")); }
        keys.AddRange(new (byte, string)[] { (0x46, "PrintScreen"), (0x47, "ScrollLock"), (0x48, "Pause"), (0x49, "Insert"), (0x4A, "Home"),
            (0x4B, "PageUp"), (0x4C, "Delete"), (0x4D, "End"), (0x4E, "PageDown"), (0x4F, "Right"), (0x50, "Left"),
            (0x51, "Down"), (0x52, "Up"), (0x54, "Num /"), (0x55, "Num *"), (0x56, "Num -"), (0x57, "Num +"), (0x58, "Num Enter") });
        for (var i = 0; i < 10; i++) { keys.Add(((byte)(0x59 + i), $"Num {(i + 1) % 10}")); }
        keys.Add((0x63, "Num ."));
        return keys.ToArray();
    }
}
