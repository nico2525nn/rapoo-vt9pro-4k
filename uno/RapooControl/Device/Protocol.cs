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

public sealed record Firmware(string Mouse, string? Dongle);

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

/// <summary>Pure frame builders, decoders, and the static catalog of the VT9 Pro 4K vendor protocol.</summary>
public static class Protocol
{
    public const ushort VendorId = 0x24AE;
    public const byte ReportId = 0xBA;
    public const int PacketLength = 32;
    public const byte StatusUnsupported = 0x00;
    public const byte StatusOk = 0x01;
    public const byte StatusPending = 0x02;

    public const ushort AddrPolling = 0x0880;
    public const ushort AddrLiftOff = 0x0884;
    public const ushort AddrDpiX = 0x0888;
    public const ushort AddrCurrentStage = 0x0898;
    public const ushort AddrSensor = 0x08C0;
    public const ushort AddrDpiY = 0x08C8;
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

    /// <summary>Decodes the 24-byte X block at 0x0888 and the 16-byte Y block at 0x08C8.</summary>
    public static DpiConfig DecodeDpi(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y)
    {
        var count = x[14] + 1 is var c and >= 1 and <= DpiConfig.Slots ? c : DpiConfig.Slots;
        var current = x[16] + 1 is var s && s >= 1 && s <= count ? s : 1;
        var stages = new DpiStage[DpiConfig.Slots];
        for (var i = 0; i < stages.Length; i++)
        {
            var dx = (int)BinaryPrimitives.ReadUInt16LittleEndian(x[(i * 2)..]);
            dx = dx is 0 or 0xFFFF ? 800 : dx;
            var dy = (int)BinaryPrimitives.ReadUInt16LittleEndian(y[(i * 2)..]);
            stages[i] = new DpiStage(i + 1, dx, dy is >= DpiConfig.MinDpi and <= DpiConfig.MaxDpi ? dy : dx);
        }
        return new DpiConfig(count, current, stages);
    }

    /// <summary>Overwrites only the slots whose decoded value differs, so vendor sentinels in unchanged slots survive.</summary>
    public static (byte[] X, byte[] Y) EncodeDpi(ReadOnlySpan<byte> rawX, ReadOnlySpan<byte> rawY, DpiConfig desired)
    {
        var current = DecodeDpi(rawX, rawY);
        var x = rawX[..16].ToArray();
        var y = rawY[..16].ToArray();
        for (var i = 0; i < DpiConfig.Slots; i++)
        {
            if (current.Stages[i] == desired.Stages[i])
            {
                continue;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(x.AsSpan(i * 2), (ushort)desired.Stages[i].X);
            BinaryPrimitives.WriteUInt16LittleEndian(y.AsSpan(i * 2), (ushort)desired.Stages[i].Y);
        }
        x[14] = y[14] = (byte)(desired.StageCount - 1);
        x[15] = y[15] = 0;
        return (x, y);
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

    /// <summary>Decodes 0x0884 (4 bytes) and 0x08C0 (8 bytes).</summary>
    public static SensorConfig DecodeSensor(ReadOnlySpan<byte> lod, ReadOnlySpan<byte> s, Opcodes ops) => new(
        LiftOff: Math.Clamp(lod[0] - 1, 0, 10),
        MotionSync: lod[1] != 0,
        PressDebounce: DecodeDebounce(s[0], ops),
        ReleaseDebounce: DecodeDebounce(s[1], ops),
        SleepMinutes: s[2],
        Ripple: (s[3] & 0x01) == 0,
        LinearCorrection: (s[3] & 0x02) == 0,
        AngleDeg: Math.Clamp((int)(sbyte)s[4], -30, 30),
        GlassMode: s[5] != 0,
        LedLowPower: s[6] != 0);

    /// <summary>Validates the whole target first, then rewrites only the fields that changed.</summary>
    public static (byte[] Lod, byte[] Sensor) EncodeSensor(ReadOnlySpan<byte> rawLod, ReadOnlySpan<byte> rawSensor, SensorConfig desired, Opcodes ops)
    {
        var (press, release) = ValidateSensor(desired, ops);
        var current = DecodeSensor(rawLod, rawSensor, ops);
        var lod = rawLod[..4].ToArray();
        var s = rawSensor[..8].ToArray();
        if (desired.LiftOff != current.LiftOff) { lod[0] = (byte)(desired.LiftOff + 1); }
        if (desired.MotionSync != current.MotionSync) { lod[1] = desired.MotionSync ? (byte)1 : (byte)0; }
        if (desired.PressDebounce != current.PressDebounce) { s[0] = press; }
        if (desired.ReleaseDebounce != current.ReleaseDebounce) { s[1] = release; }
        if (desired.SleepMinutes != current.SleepMinutes) { s[2] = (byte)desired.SleepMinutes; }
        if (desired.Ripple != current.Ripple || desired.LinearCorrection != current.LinearCorrection)
        {
            s[3] = (byte)((desired.Ripple ? 0 : 1) | (desired.LinearCorrection ? 0 : 2));
        }
        if (desired.AngleDeg != current.AngleDeg) { s[4] = (byte)(sbyte)desired.AngleDeg; }
        if (desired.GlassMode != current.GlassMode) { s[5] = desired.GlassMode ? (byte)1 : (byte)0; }
        if (desired.LedLowPower != current.LedLowPower) { s[6] = desired.LedLowPower ? (byte)1 : (byte)0; }
        return (lod, s);
    }

    public static (byte Press, byte Release) ValidateSensor(SensorConfig sensor, Opcodes ops) =>
        sensor is { LiftOff: >= 0 and <= 10, SleepMinutes: >= 2 and <= 120, AngleDeg: >= -30 and <= 30 }
            ? (EncodeDebounce(sensor.PressDebounce, ops), EncodeDebounce(sensor.ReleaseDebounce, ops))
            : throw new DeviceException(DeviceError.Invalid, sensor.ToString());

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
        keys.AddRange([(0x28, "Enter"), (0x29, "Esc"), (0x2A, "Backspace"), (0x2B, "Tab"), (0x2C, "Space"),
            (0x2D, "-"), (0x2E, "="), (0x2F, "["), (0x30, "]"), (0x31, "\\"), (0x33, ";"), (0x34, "'"),
            (0x35, "`"), (0x36, ","), (0x37, "."), (0x38, "/"), (0x39, "CapsLock")]);
        for (var i = 0; i < 12; i++) { keys.Add(((byte)(0x3A + i), $"F{i + 1}")); }
        keys.AddRange([(0x46, "PrintScreen"), (0x47, "ScrollLock"), (0x48, "Pause"), (0x49, "Insert"), (0x4A, "Home"),
            (0x4B, "PageUp"), (0x4C, "Delete"), (0x4D, "End"), (0x4E, "PageDown"), (0x4F, "Right"), (0x50, "Left"),
            (0x51, "Down"), (0x52, "Up"), (0x54, "Num /"), (0x55, "Num *"), (0x56, "Num -"), (0x57, "Num +"), (0x58, "Num Enter")]);
        for (var i = 0; i < 10; i++) { keys.Add(((byte)(0x59 + i), $"Num {(i + 1) % 10}")); }
        keys.Add((0x63, "Num ."));
        return keys.ToArray();
    }
}
