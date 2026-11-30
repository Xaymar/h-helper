using System.Buffers.Binary;
using System.Text;
using HHelper.Core.Platform;
using HHelper.Core.Profiles;
using HHelper.Core.Settings;
using HHelper.Core.Wmi;

namespace HHelper.Core.Broker;

/// <summary>Everything the broker needs besides the WMI transport. Defaults suit tests and read-only use.</summary>
public sealed class BrokerServices
{
    public IWmiEventSource? Events { get; init; }
    public Func<AppSettings> Settings { get; init; } = () => new AppSettings();
    public ISnapshotStore Snapshots { get; init; } = new MemorySnapshotStore();
    public ICheckStore Checks { get; init; } = new MemoryCheckStore();
    public IProcessProbe Processes { get; init; } = new NoProcesses();
    public IClock Clock { get; init; } = SystemClock.Instance;
    public Func<byte[]?> ReadGraphicsVariable { get; init; } = () => null;

    private sealed class NoProcesses : IProcessProbe
    {
        public IReadOnlyList<string> Running(IEnumerable<string> names) => [];
    }
}

/// <summary>
/// The privileged component (part 1 sections 1.3 and 5.1, part 2 section 10). It holds the allowlist
/// and is the only code that touches the WMI transport. The UI may only use the typed requests;
/// there is deliberately no "read or write any instance" method.
/// </summary>
public sealed partial class MsiBroker : IDisposable
{
    private readonly object _gate = new();
    private readonly CompiledProfile _profile;
    private readonly IWmiBlockTransport _transport;
    private readonly BrokerServices _services;
    private string? _ecFirmware;
    private string _graphicsMode = "unknown";
    private bool _started;

    public MsiBroker(CompiledProfile profile, string boardId, IWmiBlockTransport transport, BrokerServices? services = null)
    {
        _profile = profile;
        BoardId = boardId;
        _transport = transport;
        _services = services ?? new BrokerServices();
    }

    public string BoardId { get; }
    public CompiledProfile Profile => _profile;
    public string? EcFirmware => _ecFirmware;
    internal IClock Clock => _services.Clock;

    /// <summary>Raised on the WMI notification thread for every MSI event (part 1, 3.8).</summary>
    public event Action<MsiEvent>? EventReceived;

    /// <summary>Messages about restores, refused or failed writes and checks, for the UI log.</summary>
    public event Action<string>? Log;

    internal void Write(string message) => Log?.Invoke(message);

    public IReadOnlyCollection<string> Fans => (IReadOnlyCollection<string>?)_profile.Source.FanCurves?.Fans.Keys ?? [];

    public bool ExperimentalEnabled => _services.Settings().ExperimentalEnabledFor(BoardId);

    internal AppSettings Settings => _services.Settings();

    /// <summary>On start: model gate, open blocks, read EC info, automatic read-only checks, crash recovery.</summary>
    public void Start()
    {
        // Model gate (part 1, rule 10).
        if (!_profile.Source.Match.BaseBoardProduct.Any(b => string.Equals(b, BoardId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Unsupported model: board '{BoardId}' is not covered by profile '{_profile.Id}'.");

        var probe = _profile.InstanceProbe ?? throw new InvalidOperationException("Profile has no instance probe.");
        lock (_gate)
        {
            if (!_transport.Resolve(probe.BlockGuid, probe.Instance))
                throw new InvalidOperationException("No ACPI WMI device answered for this model's data blocks.");
            _started = true;
        }

        _ecFirmware = ReadEcInfo();
        _graphicsMode = DecodeGraphics(_services.ReadGraphicsVariable(), _profile.Source.Graphics);

        if (_services.Events is not null && _profile.EventGuid is Guid eventGuid)
            _services.Events.Subscribe(eventGuid, OnEventPayload);

        // Crash recovery (part 2, 2.3): a fan snapshot on disk means a custom curve may still be active.
        if (!Settings.KeepFanCurveOnExit && Fans.Any(f => _services.Snapshots.Load(f) is not null))
            TryRun("restore the factory fan curve", RestoreFactoryFans);

        RunCheck(CheckIds.P1);
        RunCheck(CheckIds.F1);
    }

    // ---- Read requests ------------------------------------------------------------------

    /// <summary>Part 1, 5.2. Call from one poll thread only.</summary>
    public Telemetry GetTelemetry()
    {
        var power = TryRead("power.flags");
        return new Telemetry(
            _services.Clock.Now,
            TryRead("cpu.temperature"),
            TryRead("gpu.temperature"),
            TryRead("cpu.fanSpeed"),
            TryRead("gpu.fanSpeed"),
            ReadPair("fan.cpu.tach.high", "fan.cpu.tach.low"),
            ReadPair("fan.gpu.tach.high", "fan.gpu.tach.low"),
            power is int p ? (p & 0x01) != 0 : null);
    }

    /// <summary>Raw battery instances for diagnostics (part 1, 3.2 and 3.3). Units are unconfirmed.</summary>
    public (IReadOnlyList<RawValue> Main, IReadOnlyList<RawValue> Second) GetBatteryExtras()
    {
        var main = ReadRaw("battery.main").Concat(ReadRaw("battery.main.extra")).ToList();
        return (main, ReadRaw("battery.second"));
    }

    public Diagnostics GetDiagnostics() => new(
        _profile.Id,
        BoardId,
        _ecFirmware,
        TryRead("mode.a"),
        TryRead("mode.b"),
        TryRead("device.flags"),
        TryRead("device.caps"),
        TryRead("display.brightness"),
        TryRead("keyboard.backlight"),
        TryRead("perf.mode"),
        TryRead("fan.mode"),
        TryRead("battery.forceDischarge"),
        _graphicsMode,
        _transport.InstanceBase);

    public FanCurve GetFanCurve(string fan)
    {
        var def = FanDef(fan);
        byte? last = def.SpeedLast is { } l ? (byte)ReadInstance(_profile.Feature(l)[0]) : null;
        return new FanCurve(
            _profile.Feature(def.Thresholds).Select(e => (byte)ReadInstance(e)).ToArray(),
            _profile.Feature(def.Speeds).Select(e => (byte)ReadInstance(e)).ToArray(),
            last);
    }

    public bool HasFanSnapshot(string fan) => _services.Snapshots.Load(fan) is not null;

    /// <summary>Restores the factory fan state on exit (part 1 3.6, part 2 2.3) unless the user keeps the curve.</summary>
    public void OnExit()
    {
        if (!_started || Settings.KeepFanCurveOnExit) return;
        if (Fans.Any(f => _services.Snapshots.Load(f) is not null))
            TryRun("restore the factory fan curve", RestoreFactoryFans);
    }

    public void Dispose()
    {
        _services.Events?.Dispose();
        lock (_gate) _transport.Dispose();
    }

    // ---- Internals: allowlisted reads and writes ----------------------------------------

    internal FanDefinition FanDef(string fan)
        => _profile.Source.FanCurves?.Fans.GetValueOrDefault(fan)
           ?? throw new ArgumentException($"Unknown fan '{fan}'.", nameof(fan));

    internal AllowlistEntry One(string feature)
        => _profile.Feature(feature) is { Count: 1 } list ? list[0] : throw new InvalidOperationException($"Feature {feature} is not available on this model.");

    internal int? TryRead(string feature)
    {
        var entries = _profile.Feature(feature);
        if (entries.Count != 1) return null;
        try { return ReadInstance(entries[0]); }
        catch (WmiException) { return null; }
    }

    private void TryRun(string what, Action action)
    {
        try { action(); }
        catch (Exception e) { Write($"Could not {what}: {e.Message}"); }
    }

    private IReadOnlyList<RawValue> ReadRaw(string feature)
        => _profile.Feature(feature).Select(e =>
        {
            int? v;
            try { v = ReadInstance(e); } catch (WmiException) { v = null; }
            return new RawValue(e.Feature, e.BlockName, e.Instance, v, e.Spec, e.Note);
        }).ToList();

    /// <summary>Part 1, 5.2 read_pair: high byte first, read twice, accept only matching reads.</summary>
    private TachReading ReadPair(string highFeature, string lowFeature)
    {
        var high = _profile.Feature(highFeature);
        var low = _profile.Feature(lowFeature);
        if (high.Count != 1 || low.Count != 1) return new TachReading(null, false);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var a = (ReadInstance(high[0]) << 8) | ReadInstance(low[0]);
                var b = (ReadInstance(high[0]) << 8) | ReadInstance(low[0]);
                if (a == b) return new TachReading(a, false);
            }
            return new TachReading(null, true);
        }
        catch (WmiException) { return new TachReading(null, false); }
    }

    private string? ReadEcInfo()
    {
        var entries = _profile.Feature("ec.info");
        if (entries.Count == 0) return null;
        try { return DecodeEcInfo(entries.Select(e => (byte)ReadInstance(e)).ToArray()); }
        catch (WmiException) { return null; }
    }

    /// <summary>Part 1, 3.11: printable ASCII or zero is shown as text, anything else as hex.</summary>
    public static string DecodeEcInfo(ReadOnlySpan<byte> bytes)
    {
        var printable = true;
        foreach (var b in bytes) printable &= b == 0 || (b >= 0x20 && b < 0x7F);
        if (printable)
        {
            var text = new StringBuilder();
            foreach (var b in bytes) text.Append(b == 0 ? ' ' : (char)b);
            return text.ToString().Trim();
        }
        return Convert.ToHexString(bytes);
    }

    /// <summary>Part 1, 4.2: read-only decode of the AMD setup variable.</summary>
    public static string DecodeGraphics(byte[]? data, GraphicsDefinition? def)
    {
        if (def is null) return "not described for this model";
        if (data is null) return "unknown (variable not readable)";
        string Field(int offset, Dictionary<string, string> values)
            => offset < data.Length
                ? values.GetValueOrDefault(data[offset].ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? $"value {data[offset]}"
                : "out of range";
        return $"{Field(def.ModeOffset, def.ModeValues)}, primary {Field(def.PrimaryOffset, def.PrimaryValues)}";
    }

    private void OnEventPayload(byte[] payload)
    {
        // Part 1, 3.8 and 5.3: byte 0 is the code, byte 1 the argument. The payload is never fetched any other way.
        var code = payload.Length > 0 ? payload[0] : (byte)0;
        var arg = payload.Length > 1 ? payload[1] : (byte)0;
        var group = _profile.EventGroupByCode.GetValueOrDefault(code);
        EventReceived?.Invoke(new MsiEvent(_services.Clock.Now, code, arg, group));
    }

    /// <summary>Part 1, 5.1 read_instance.</summary>
    internal int ReadInstance(AllowlistEntry requested)
    {
        var entry = _profile.Find(requested.BlockGuid, requested.Instance);
        if (entry is null || SafetyRules.IsForbiddenInstance(requested.BlockGuid, requested.Instance))
            throw new InvalidOperationException($"Refused read of {requested.BlockName} instance {requested.Instance}: not allowlisted.");

        byte[] data;
        lock (_gate)
        {
            if (!_started) throw new InvalidOperationException("Broker not started.");
            data = _transport.Query(entry.BlockGuid, entry.Instance);
        }
        return Decode(entry.Kind, data);
    }

    /// <summary>
    /// Whole-byte write of an allowed value, then read back (part 1, rule 7). Callers check the
    /// feature gate first; this enforces only the allowlist and the code-level ceiling.
    /// </summary>
    internal void WriteValue(AllowlistEntry requested, byte value)
    {
        var entry = WritableEntry(requested);
        if (!(entry.Write!.AllowsValue(value) && SafetyRules.AllowsValue(entry.BlockGuid, entry.Instance, value)))
            throw new WriteRefusedException($"Refused write of 0x{value:X2} to {entry.BlockName} instance {entry.Instance}: value not allowed.");
        RawSet(entry, value);
        var readBack = ReadInstance(entry);
        if (readBack != value)
            throw new WriteVerifyFailedException($"{entry.BlockName} instance {entry.Instance}: wrote 0x{value:X2}, read back 0x{readBack:X2}.");
    }

    /// <summary>
    /// Read-modify-write of single bits, then read back. Every bit outside <paramref name="set"/> and
    /// <paramref name="clear"/> must come back unchanged; if not, the pre-read byte is written back.
    /// </summary>
    /// <returns>(before, after) byte values.</returns>
    internal (byte Before, byte After) WriteBits(AllowlistEntry requested, byte set, byte clear)
    {
        var entry = WritableEntry(requested);
        var changed = (byte)(set | clear);
        if ((set & clear) != 0 || !(entry.Write!.AllowsBits(changed) && SafetyRules.AllowsBits(entry.BlockGuid, entry.Instance, changed)))
            throw new WriteRefusedException($"Refused bit write to {entry.BlockName} instance {entry.Instance}: bits 0x{changed:X2} not allowed.");

        var before = (byte)ReadInstance(entry);
        var target = (byte)((before & ~clear) | set);
        if (target == before) return (before, before);
        RawSet(entry, target);
        var after = (byte)ReadInstance(entry);
        if (after != target)
        {
            if ((after & ~changed) != (before & ~changed))
            {
                // Other bits moved: put the whole pre-read byte back (part 2, 2.4).
                try { RawSet(entry, before); } catch (Exception) { /* reported below */ }
            }
            throw new WriteVerifyFailedException($"{entry.BlockName} instance {entry.Instance}: wanted 0x{target:X2}, read back 0x{after:X2} (was 0x{before:X2}).");
        }
        return (before, after);
    }

    /// <summary>Writes a byte that differs from <paramref name="stored"/> only in allowed bits (forced-discharge rule, part 2 4.3).</summary>
    internal void WriteFromStored(AllowlistEntry requested, byte stored, byte target)
    {
        var entry = WritableEntry(requested);
        var changed = (byte)(stored ^ target);
        if (!(entry.Write!.AllowsBits(changed) && SafetyRules.AllowsBits(entry.BlockGuid, entry.Instance, changed)) || entry.Write.Mask is null)
            throw new WriteRefusedException($"Refused write to {entry.BlockName} instance {entry.Instance}: bits 0x{changed:X2} not allowed.");
        RawSet(entry, target);
    }

    private AllowlistEntry WritableEntry(AllowlistEntry requested)
    {
        var entry = _profile.Find(requested.BlockGuid, requested.Instance);
        if (entry is null || !entry.CanWrite || SafetyRules.IsForbiddenInstance(entry.BlockGuid, entry.Instance)
            || SafetyRules.CeilingFor(entry.BlockGuid, entry.Instance) is null || entry.Kind != WmiValueKind.U8)
            throw new WriteRefusedException($"Refused write of {requested.BlockName} instance {requested.Instance}: not writable.");
        return entry;
    }

    private void RawSet(AllowlistEntry entry, byte value)
    {
        lock (_gate)
        {
            if (!_started) throw new InvalidOperationException("Broker not started.");
            // Write a buffer the same size the firmware returns for this instance (value in byte 0, rest zero).
            var size = Math.Max(1, _transport.Query(entry.BlockGuid, entry.Instance).Length);
            var buffer = new byte[size];
            buffer[0] = value;
            _transport.Set(entry.BlockGuid, entry.Instance, buffer);
        }
    }

    internal static int Decode(WmiValueKind kind, byte[] data) => kind switch
    {
        WmiValueKind.U8 when data.Length >= 1 => data[0],
        WmiValueKind.S16 when data.Length >= 2 => BinaryPrimitives.ReadInt16LittleEndian(data),
        _ => throw new WmiException($"Instance returned {data.Length} bytes, too short for {kind}.", 0),
    };
}
