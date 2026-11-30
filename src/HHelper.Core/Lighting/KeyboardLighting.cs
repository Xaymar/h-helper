using HHelper.Core.Broker;
using HHelper.Core.Platform;
using HHelper.Core.Profiles;

namespace HHelper.Core.Lighting;

/// <summary>An open HID collection that takes feature reports of a fixed length.</summary>
public interface IHidFeatureDevice : IDisposable
{
    void SetFeature(byte[] report);
    /// <summary>Gets feature report <paramref name="reportId"/>; the returned buffer has the report length.</summary>
    byte[] GetFeature(byte reportId);
}

public interface IHidLocator
{
    /// <summary>Opens the collection with this VID/PID whose feature reports are <paramref name="reportLength"/> bytes; null if none.</summary>
    IHidFeatureDevice? Open(ushort vendorId, ushort productId, int reportLength);
}

/// <summary>Stores the first lighting state read from the controller (spec part 2, 3.2: "Restore lighting").</summary>
public interface ILightingStateStore
{
    byte[]? LoadFactory();
    void SaveFactory(byte[] state);
}

public sealed class FileLightingStateStore(string path) : ILightingStateStore
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "H-Helper", "lighting-factory.bin");

    public byte[]? LoadFactory()
    {
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
    }

    public void SaveFactory(byte[] state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var s = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            s.Write(state);
            s.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class MemoryLightingStateStore : ILightingStateStore
{
    public byte[]? Factory;
    public byte[]? LoadFactory() => Factory?.ToArray();
    public void SaveFactory(byte[] state) => Factory = state.ToArray();
}

public enum LightingEffect : byte
{
    Off = 0,
    Static = 1,
    Breathing = 2,
    Flashing = 3,
    DoubleFlash = 4,
    ColourCycle = 5,
    Rainbow = 6,
}

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>What the user picks. Speed and Brightness are parameters A and B of the state buffer.</summary>
public sealed record LightingSettings(LightingEffect Effect, byte Speed, byte Brightness, IReadOnlyList<Rgb> Colours);

/// <summary>A decoded 64-byte state buffer.</summary>
public sealed record LightingState(byte[] Raw)
{
    public LightingEffect Effect => (LightingEffect)Raw[2];
    public byte Speed => Raw[3];
    public byte Brightness => Raw[4];
    public int ColourCount => Raw[5];
    public IReadOnlyList<Rgb> Colours => Enumerable.Range(0, 7).Select(i => new Rgb(Raw[6 + 3 * i], Raw[7 + 3 * i], Raw[8 + 3 * i])).ToList();

    public LightingSettings ToSettings()
        => new(Effect, Speed, Brightness, Colours.Take(Math.Clamp(ColourCount, 1, 7)).ToList());

    public override string ToString() => $"{Effect}, A={Speed}, B={Brightness}, {ColourCount} colour(s) {string.Join(" ", Colours.Take(ColourCount))}";
}

/// <summary>
/// Buffer builder for the keyboard controller (spec part 2, 3.2). This is the only place buffers are built,
/// and it refuses every command except query 0x91/0x01, query 0x91/0x02 and set (report 2).
/// </summary>
public static class RgbProtocol
{
    public const int Length = 64;
    public const byte QueryReport = 0x01;
    public const byte SetReport = 0x02;
    public const byte QueryCommand = 0x91;
    public const byte SubFirmware = 0x01;
    public const byte SubState = 0x02;

    public static readonly IReadOnlyList<Rgb> CyclePalette =
    [
        new(255, 0, 0), new(255, 128, 0), new(255, 255, 0), new(0, 255, 0), new(0, 255, 255), new(0, 0, 255), new(160, 0, 255),
    ];

    public static byte[] BuildQuery(byte command, byte sub)
    {
        if (command != QueryCommand || sub is not (SubFirmware or SubState))
            throw new WriteRefusedException($"Refused lighting command 0x{command:X2}/0x{sub:X2}: not allowlisted.");
        var b = new byte[Length];
        Array.Fill(b, (byte)0xCC);
        b[0] = QueryReport;
        b[1] = command;
        b[2] = sub;
        return b;
    }

    /// <summary>Starts from the state read back and changes bytes 2..26 only.</summary>
    public static byte[] BuildSet(byte[] stateReadBack, LightingSettings s)
    {
        if (stateReadBack.Length != Length || stateReadBack[0] != SetReport)
            throw new WriteRefusedException("The lighting state read from the keyboard is not a valid state buffer; refusing to write.");
        if (!Enum.IsDefined(s.Effect)) throw new WriteRefusedException($"Unknown effect {(byte)s.Effect}.");
        if (s.Speed > 2) throw new WriteRefusedException("Speed must be 0..2.");
        if (s.Brightness > 10) throw new WriteRefusedException("Brightness must be 0..10.");
        if (s.Colours.Count is < 1 or > 7) throw new WriteRefusedException("Use 1 to 7 colours.");

        var b = stateReadBack.ToArray();
        b[0] = SetReport;
        b[2] = (byte)s.Effect;
        b[3] = s.Speed;
        b[4] = s.Brightness;
        b[5] = (byte)s.Colours.Count;
        for (var i = 0; i < 7; i++)
        {
            var c = i < s.Colours.Count ? s.Colours[i] : new Rgb(stateReadBack[6 + 3 * i], stateReadBack[7 + 3 * i], stateReadBack[8 + 3 * i]);
            b[6 + 3 * i] = c.R;
            b[7 + 3 * i] = c.G;
            b[8 + 3 * i] = c.B;
        }
        return b;
    }

    /// <summary>Set buffer that puts a saved state's bytes 2..26 back, after the same range checks as <see cref="BuildSet"/>.</summary>
    public static byte[] BuildRestore(byte[] stateReadBack, byte[] saved)
    {
        if (saved.Length != Length) throw new WriteRefusedException("The saved lighting state is not a valid state buffer.");
        var b = BuildSet(stateReadBack, new LightingState(saved).ToSettings());
        Array.Copy(saved, 6, b, 6, 21);
        return b;
    }

    /// <summary>Applies the preset rules: one colour for static/breathing/flash; seven for colour cycle; off sets B to 0.</summary>
    public static LightingSettings Normalize(LightingSettings s) => s.Effect switch
    {
        LightingEffect.Off => s with { Brightness = 0, Colours = s.Colours.Take(1).DefaultIfEmpty(new Rgb(255, 255, 255)).ToList() },
        LightingEffect.ColourCycle or LightingEffect.Rainbow => s with { Colours = s.Colours.Count == 7 ? s.Colours : CyclePalette },
        _ => s with { Colours = s.Colours.Take(1).DefaultIfEmpty(new Rgb(255, 255, 255)).ToList() },
    };
}

/// <summary>
/// Keyboard RGB (spec part 2, 3.2), in the UI process. Gated by check R1, the experimental switch,
/// and MSI's lighting service (LEDKeeper2) not running. Without R2, speed and brightness stay at A = 1, B = 10.
/// </summary>
public sealed class KeyboardLighting : IDisposable
{
    private readonly object _lock = new();
    private readonly KeyboardRgbDefinition? _def;
    private readonly IHidLocator _locator;
    private readonly ILightingStateStore _store;
    private readonly ICheckStore _checks;
    private readonly IProcessProbe _processes;
    private readonly IReadOnlyList<string> _lightingProcesses;
    private readonly Func<bool> _experimental;
    private readonly IClock _clock;
    private IHidFeatureDevice? _device;
    private byte[]? _lastApplied;

    public KeyboardLighting(CompiledProfile profile, IHidLocator locator, ILightingStateStore store, ICheckStore checks,
        IProcessProbe processes, Func<bool> experimentalEnabled, IClock clock)
    {
        _def = profile.Source.KeyboardRgb;
        _locator = locator;
        _store = store;
        _checks = checks;
        _processes = processes;
        _lightingProcesses = profile.Source.Coexistence?.Lighting ?? [];
        _experimental = experimentalEnabled;
        _clock = clock;
    }

    public event Action<string>? Log;

    /// <summary>The controller's firmware version (query 0x91/0x01), once read.</summary>
    public string? Firmware { get; private set; }

    public bool Present { get { lock (_lock) return EnsureOpen() is not null; } }

    /// <summary>Opens the device and runs R1 (read-only). Returns false and hides the feature if the controller is missing.</summary>
    public bool Start()
    {
        lock (_lock)
        {
            if (EnsureOpen() is null) return false;
            RunR1Locked();
            return true;
        }
    }

    public CheckResult RunR1()
    {
        lock (_lock) return RunR1Locked();
    }

    private CheckResult RunR1Locked()
    {
        bool passed;
        string detail;
        try
        {
            var fw = QueryLocked(RgbProtocol.SubFirmware);
            Firmware = $"{fw[4]:X2}{fw[5]:X2}";
            var state = QueryLocked(RgbProtocol.SubState);
            passed = state[0] == RgbProtocol.SetReport;
            detail = passed ? $"firmware {Firmware}; state {new LightingState(state)}" : $"state byte 0 is 0x{state[0]:X2}, expected 0x02";
            if (passed && _store.LoadFactory() is null)
            {
                _store.SaveFactory(state);
                Say("Saved the current keyboard lighting as the factory state.");
            }
        }
        catch (Exception e) when (e is not WriteRefusedException)
        {
            passed = false;
            detail = $"no answer: {e.Message}";
        }
        return Record(CheckIds.R1, passed, detail);
    }

    public bool CheckPassed(string id)
        => Firmware is not null && _checks.Load().TryGetValue(id, out var r) && r.Passed && r.EcFirmware == FirmwareTag;

    private string FirmwareTag => $"RGB {Firmware}";

    private CheckResult Record(string id, bool passed, string detail)
    {
        var r = new CheckResult(id, passed, detail, FirmwareTag, _clock.Now);
        _checks.Save(r);
        Say($"Check {id} {(passed ? "passed" : "failed")}: {detail}");
        return r;
    }

    public FeatureStatus Status()
    {
        if (_def is null) return FeatureStatus.No("Not available on this model.");
        lock (_lock)
        {
            if (EnsureOpen() is null) return FeatureStatus.No("The keyboard lighting controller was not found.");
        }
        if (!CheckPassed(CheckIds.R1)) return FeatureStatus.No("Needs check R1 to pass first (Checks tab).");
        if (_processes.Running(_lightingProcesses) is { Count: > 0 } running)
            return FeatureStatus.No($"MSI's lighting service is running ({string.Join(", ", running)}). Close it to use keyboard lighting here.");
        if (!_experimental()) return FeatureStatus.No("Experimental controls are off. Turn them on in Settings by typing this laptop's board ID.");
        return FeatureStatus.Ok;
    }

    /// <summary>Whether the speed and brightness sliders may be shown (R2 passed).</summary>
    public bool ParametersConfirmed => CheckPassed(CheckIds.R2);

    public LightingState ReadState()
    {
        lock (_lock) return new LightingState(QueryLocked(RgbProtocol.SubState));
    }

    public void Apply(LightingSettings settings)
    {
        Require();
        lock (_lock) ApplyLocked(Constrain(RgbProtocol.Normalize(settings)));
    }

    /// <summary>Writes the state saved on the first successful read back to the keyboard.</summary>
    public void RestoreFactory()
    {
        Require();
        var factory = _store.LoadFactory() ?? throw new WriteRefusedException("No saved factory lighting state.");
        lock (_lock) ApplyLocked(current => RgbProtocol.BuildRestore(current, factory));
    }

    /// <summary>After resume or a device arrival: re-open the device and re-send the last applied state.</summary>
    public void Reapply()
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = null;
            if (_lastApplied is null || !Status().Available) return;
            try
            {
                Open().SetFeature(_lastApplied);
                Say("Re-sent the keyboard lighting.");
            }
            catch (Exception e) { Say($"Could not re-send the keyboard lighting: {e.Message}"); }
        }
    }

    /// <summary>
    /// R2, with consent: breathing with A = 0, 1, 2 (5 s each), then static with B = 0, 5, 10, then the previous state.
    /// The UI then asks the user what changed and calls <see cref="RecordR2"/>.
    /// </summary>
    public void RunR2Demo(Action<string> narrate)
    {
        Require();
        lock (_lock)
        {
            var before = QueryLocked(RgbProtocol.SubState);
            var colour = new LightingState(before).Colours[0];
            if (colour == default) colour = new Rgb(255, 255, 255);
            try
            {
                foreach (byte a in new byte[] { 0, 1, 2 })
                {
                    narrate($"Breathing, parameter A = {a}");
                    ApplyLocked(new LightingSettings(LightingEffect.Breathing, a, 10, [colour]), remember: false);
                    _clock.Sleep(TimeSpan.FromSeconds(5));
                }
                foreach (byte b in new byte[] { 0, 5, 10 })
                {
                    narrate($"Static, parameter B = {b}");
                    ApplyLocked(new LightingSettings(LightingEffect.Static, 1, b, [colour]), remember: false);
                    _clock.Sleep(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                try { Open().SetFeature(RgbProtocol.BuildRestore(QueryLocked(RgbProtocol.SubState), before)); }
                catch (Exception e) { Say($"Could not restore the keyboard lighting after R2: {e.Message}"); }
            }
        }
    }

    public CheckResult RecordR2(bool userConfirmed)
        => Record(CheckIds.R2, userConfirmed, userConfirmed ? "user confirmed A = speed, B = brightness" : "user did not confirm; speed and brightness stay fixed");

    private LightingSettings Constrain(LightingSettings s)
        => ParametersConfirmed ? s : s with { Speed = 1, Brightness = s.Effect == LightingEffect.Off ? (byte)0 : (byte)10 };

    private void Require()
    {
        var s = Status();
        if (!s.Available) throw new WriteRefusedException(s.Reason!);
    }

    private void ApplyLocked(LightingSettings settings, bool remember = true)
        => ApplyLocked(current => RgbProtocol.BuildSet(current, settings), remember);

    private void ApplyLocked(Func<byte[], byte[]> build, bool remember = true)
    {
        // Every set starts from a fresh state read; a failed read refuses the write.
        byte[] current;
        try { current = QueryLocked(RgbProtocol.SubState); }
        catch (Exception e) when (e is not WriteRefusedException)
        {
            throw new WriteRefusedException($"Could not read the current lighting state ({e.Message}); refusing to write.");
        }
        var buffer = build(current);
        Open().SetFeature(buffer);
        if (remember) _lastApplied = buffer;
        Say($"Keyboard lighting: {new LightingState(buffer)}.");
    }

    private byte[] QueryLocked(byte sub)
    {
        var device = Open();
        device.SetFeature(RgbProtocol.BuildQuery(RgbProtocol.QueryCommand, sub));
        var answer = device.GetFeature(RgbProtocol.QueryReport);
        if (answer.Length != RgbProtocol.Length) throw new IOException($"Answer has {answer.Length} bytes, expected {RgbProtocol.Length}.");
        return answer;
    }

    private IHidFeatureDevice Open() => EnsureOpen() ?? throw new IOException("The keyboard lighting controller was not found.");

    private IHidFeatureDevice? EnsureOpen()
    {
        if (_device is not null || _def is null) return _device;
        _device = _locator.Open(ProfileLoader.ParseUShort(_def.VendorId), ProfileLoader.ParseUShort(_def.ProductId), _def.ReportLength);
        return _device;
    }

    private void Say(string message) => Log?.Invoke(message);

    public void Dispose()
    {
        lock (_lock)
        {
            _device?.Dispose();
            _device = null;
        }
    }
}
