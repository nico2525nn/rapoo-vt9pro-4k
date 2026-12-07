using System.Diagnostics;

namespace RapooControl.Device;

/// <summary>An unsolicited report from the notification collection.</summary>
public abstract record Notification
{
    /// <summary>0xBB battery report; a null battery means the wireless mouse went to sleep.</summary>
    public sealed record BatteryChanged(Battery? Battery) : Notification;

    /// <summary>Wake, DPI, cable, or onboard profile change: the settings may have moved.</summary>
    public sealed record Wake : Notification;

    public static Notification? Parse(ReadOnlySpan<byte> raw) => raw switch
    {
        [0xBB, _, _, var online, _, var charging, var percent, ..] =>
            new BatteryChanged(online != 0 ? new Battery(Math.Min((int)percent, 100), charging > 1) : null),
        [0xBD, 0x01, _, ..] or [0x06, ..] => new Wake(),
        _ => null,
    };
}

/// <summary>
/// One opened mouse. Not thread-safe: the owning <see cref="DeviceService"/> calls it from one thread.
/// Notifications are read on a private thread and handed to <c>onNotification</c>.
/// </summary>
public sealed class MouseClient : IDisposable
{
    private const int Retries = 2;
    private const int BusyPolls = 6;

    private readonly IHidDevice? _command;
    private readonly IHidDevice? _report;
    private readonly Thread? _reader;
    private readonly bool _fast;
    private long _lastExchange;
    private volatile bool _closed;

    private MouseClient(Endpoint endpoint, IHidDevice? command, IHidDevice? report, bool fast, Action<Notification> onNotification, Action<Exception> onReadFailed)
    {
        Endpoint = endpoint;
        Opcodes = endpoint.Model.Opcodes;
        _command = command;
        _report = report;
        _fast = fast;
        if (report is not null)
        {
            _reader = new Thread(() => ReadNotifications(report, onNotification, onReadFailed)) { IsBackground = true, Name = "rapoo-reports" };
            _reader.Start();
        }
    }

    public Endpoint Endpoint { get; }

    public Model Model => Endpoint.Model;

    /// <summary>Switches to the other generation when the battery query is unsupported.</summary>
    public Opcodes Opcodes { get; private set; }

    /// <summary>Opens the best endpoint. Passive (0-TX) opens only the notification collection and can never send.</summary>
    public static MouseClient Open(IHidProvider provider, bool passive, bool fast, Action<Notification> onNotification, Action<Exception> onReadFailed)
    {
        var endpoints = Endpoint.Match(provider.Enumerate(), out var ambiguous);
        DeviceException? failure = null;
        foreach (var endpoint in endpoints.Where(e => !passive || e.Report is not null))
        {
            IHidDevice? command = null;
            try
            {
                command = passive ? null : provider.Open(endpoint.Command, write: true);
                var report = endpoint.Report is { } info ? provider.Open(info, write: false) : null;
                return new MouseClient(endpoint, command, report, fast, onNotification, onReadFailed);
            }
            catch (DeviceException ex)
            {
                command?.Dispose();
                failure ??= ex;
            }
        }
        throw failure ?? new DeviceException(ambiguous ? DeviceError.Ambiguous : DeviceError.NotFound);
    }

    public bool IsPresentIn(IReadOnlyList<HidInfo> infos)
    {
        var path = (_command is null ? Endpoint.Report : Endpoint.Command)?.Path;
        return infos.Any(info => info.Path == path);
    }

    private void ReadNotifications(IHidDevice report, Action<Notification> onNotification, Action<Exception> onReadFailed)
    {
        while (!_closed)
        {
            try
            {
                if (report.Read(TimeSpan.FromMilliseconds(500)) is { } packet && Notification.Parse(packet) is { } notification)
                {
                    onNotification(notification);
                }
            }
            catch (Exception ex) when (ex is DeviceException or IOException or ObjectDisposedException)
            {
                if (!_closed)
                {
                    onReadFailed(ex);
                }
                return;
            }
        }
    }

    // ---- reads ----

    /// <summary>Returns null when the wireless mouse is asleep. A busy dongle can answer "pending" once, so retry.</summary>
    public Battery? ReadBattery()
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = Exchange(Protocol.Command(Model, Opcodes.Battery), write: false);
            if (response[0] == Protocol.StatusUnsupported)
            {
                var other = Exchange(Protocol.Command(Model, Opcodes.Alternate().Battery), write: false);
                if (other[0] != Protocol.StatusUnsupported)
                {
                    Opcodes = Opcodes.Alternate();
                    response = other;
                }
            }
            var battery = Protocol.ParseBattery(response);
            if (battery is not null || attempt == 2)
            {
                return battery;
            }
            Thread.Sleep(_fast ? 1 : 200);
        }
    }

    public Snapshot ReadSnapshot(long generation)
    {
        var battery = ReadBattery() ?? throw new DeviceException(DeviceError.Asleep);
        var firmware = Version(Model.Target, Opcodes.Mouse) is { } mouse
            ? new Firmware(mouse, Model.Link == Link.Wireless ? Version(0xFF, Opcodes.Dongle) : null)
            : null;
        var dpi = Protocol.DecodeDpi(ReadMemory(Protocol.AddrDpiX, 24), ReadMemory(Protocol.AddrDpiY, 24));
        var polling = Protocol.DecodePollingRate(ReadMemory(Protocol.AddrPolling, 4)[0]);
        var sensor = Protocol.DecodeSensor(ReadMemory(Protocol.AddrLiftOff, 4), ReadMemory(Protocol.AddrSensor, 8), Opcodes);
        return new Snapshot(generation, Model, Opcodes, battery, firmware, polling, dpi, sensor, Protocol.DecodeButtons(ReadButtonTable()));
    }

    private string? Version(byte target, byte opcode)
    {
        var response = Exchange(Protocol.Frame(target, opcode, []), write: false);
        return response[0] == Protocol.StatusOk ? Protocol.ParseFirmware(response) : null;
    }

    private byte[] ReadMemory(ushort address, int count)
    {
        var response = Exchange(Protocol.Command(Model, Opcodes.Read, Protocol.MemoryArgs(address, count)), write: false);
        return response[0] switch
        {
            Protocol.StatusOk => response[4..(4 + count)],
            Protocol.StatusPending => throw new DeviceException(DeviceError.Asleep),
            var status => throw new DeviceException(DeviceError.Io, $"read {address:X4} status {status:X2}"),
        };
    }

    private byte[] ReadButtonTable() =>
        [.. ReadMemory(Protocol.AddrButtons, 24), .. ReadMemory(Protocol.AddrButtons + 24, 24), .. ReadMemory(Protocol.AddrButtons + 48, 8)];

    // ---- writes: each returns how many memory blocks it changed ----

    public int SetPollingRate(int hz)
    {
        if (hz > Model.MaxRateHz)
        {
            throw new DeviceException(DeviceError.Invalid, $"{hz} Hz > {Model.MaxRateHz} Hz");
        }
        var code = Protocol.EncodePollingRate(hz);
        var current = ReadMemory(Protocol.AddrPolling, 4);
        return Write((Protocol.AddrPolling, [code, current[1], Model.Link == Link.Wired ? code : current[2], current[3]], current));
    }

    public int SetDpi(DpiConfig desired)
    {
        desired = desired.Normalized();
        var x = ReadMemory(Protocol.AddrDpiX, 24);
        var y = ReadMemory(Protocol.AddrDpiY, 24);
        var stage = ReadMemory(Protocol.AddrCurrentStage, 4);
        var (nextX, nextY) = Protocol.EncodeDpi(x, y, desired);
        return Write(
            (Protocol.AddrDpiX, nextX, x[..16]),
            (Protocol.AddrDpiY, nextY, y[..16]),
            (Protocol.AddrCurrentStage, [(byte)(desired.CurrentStage - 1), stage[1], stage[2], stage[3]], stage));
    }

    public int SetSensor(SensorConfig desired)
    {
        var lod = ReadMemory(Protocol.AddrLiftOff, 4);
        var sensor = ReadMemory(Protocol.AddrSensor, 8);
        var (nextLod, nextSensor) = Protocol.EncodeSensor(lod, sensor, desired, Opcodes);
        return Write((Protocol.AddrLiftOff, nextLod, lod), (Protocol.AddrSensor, nextSensor, sensor));
    }

    /// <summary>
    /// Writes only the slots that change, new Left Click targets first, so a failure never leaves the
    /// mouse without a clickable Left Click. Unchanged slots (for example onboard macros) are not touched.
    /// </summary>
    public int SetButtons(IReadOnlyList<ButtonMapping> desired)
    {
        Protocol.ValidateButtons(desired);
        var current = Protocol.DecodeButtons(ReadButtonTable()).ToDictionary(m => m.Slot.Id, m => m.Action);
        return Write(desired
            .OrderByDescending(m => m.Action.IsLeftClick)
            .Select(m => (m.Slot.Address, m.Action.ToArray(), current[m.Slot.Id].ToArray()))
            .ToArray());
    }

    public void FactoryReset()
    {
        Exchange(Protocol.Command(Model, Opcodes.Reset, Opcodes.ResetMagic), write: true);
        Thread.Sleep(_fast ? 0 : 180); // let the MCU reload its flash defaults
    }

    /// <summary>A failure after an applied block is <see cref="DeviceError.Partial"/>.</summary>
    private int Write(params (ushort Address, byte[] Data, byte[] Current)[] blocks)
    {
        var written = 0;
        foreach (var (address, data, _) in blocks.Where(b => !b.Data.AsSpan().SequenceEqual(b.Current)))
        {
            try
            {
                Exchange(Protocol.Command(Model, Opcodes.Write, Protocol.MemoryArgs(address, data.Length, data)), write: true);
                written++;
            }
            catch (DeviceException ex) when (written > 0)
            {
                throw new DeviceException(DeviceError.Partial, ex.Message);
            }
        }
        return written;
    }

    // ---- transport ----

    /// <summary>
    /// One paced SET_REPORT / GET_REPORT round trip. Reads are retried. A write is never resent once it
    /// left the host: a lost or unclear reply is <see cref="DeviceError.ResultUnknown"/>.
    /// </summary>
    private byte[] Exchange(byte[] frame, bool write)
    {
        var device = _command ?? throw new DeviceException(DeviceError.Locked);
        DeviceException? last = null;
        for (var attempt = 0; attempt < Retries; attempt++)
        {
            Pace();
            try
            {
                device.SetOutputReport(frame);
            }
            catch (DeviceException ex)
            {
                last = ex;
                continue;
            }
            Pace();
            for (var poll = 0; poll < BusyPolls; poll++)
            {
                byte[] response;
                try
                {
                    response = Protocol.Normalize(device.GetInputReport(Protocol.ReportId, Protocol.PacketLength)).ToArray();
                }
                catch (DeviceException ex) when (!write)
                {
                    last = ex;
                    break;
                }
                catch (DeviceException ex)
                {
                    throw new DeviceException(DeviceError.ResultUnknown, ex.Message);
                }
                finally
                {
                    _lastExchange = Stopwatch.GetTimestamp();
                }

                var status = response.Length > 0 ? response[0] : -1;
                var settling = (status == Protocol.StatusPending && poll < BusyPolls - 1) ||
                    (status == Protocol.StatusUnsupported && poll < 2);
                if (status == Protocol.StatusOk || (!write && !settling && status is Protocol.StatusPending or Protocol.StatusUnsupported))
                {
                    return response;
                }
                if (write && !settling)
                {
                    throw new DeviceException(DeviceError.ResultUnknown, $"status {status:X2}");
                }
                if (!settling)
                {
                    last = new DeviceException(DeviceError.Io, $"status {status:X2}");
                    break;
                }
                Thread.Sleep(_fast ? 1 : 25);
            }
        }
        throw last ?? new DeviceException(DeviceError.Io);
    }

    /// <summary>The firmware needs a gap between reports (5 ms wired, 35 ms through the dongle).</summary>
    private void Pace()
    {
        var wait = (_fast ? TimeSpan.Zero : Model.StepDelay) - Stopwatch.GetElapsedTime(_lastExchange);
        if (wait > TimeSpan.Zero)
        {
            Thread.Sleep(wait);
        }
        _lastExchange = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        _closed = true;
        _report?.Dispose();
        _reader?.Join(TimeSpan.FromSeconds(2));
        _command?.Dispose();
    }
}
