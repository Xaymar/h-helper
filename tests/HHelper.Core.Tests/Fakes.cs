using HHelper.Core.Broker;
using HHelper.Core.Platform;
using HHelper.Core.Profiles;
using HHelper.Core.Settings;
using HHelper.Core.Wmi;

namespace HHelper.Core.Tests;

/// <summary>An in-memory stand-in for the firmware: one value per (GUID, instance), with an access log.</summary>
internal sealed class FakeTransport : IWmiBlockTransport
{
    public readonly Dictionary<(Guid, int), int> Values = new();
    public readonly List<(string Op, Guid Guid, int Instance, int Value)> Log = new();
    public Func<Guid, int, int, int>? OnSetStores; // (guid, instance, value) -> value actually stored
    public Func<Guid, int, int?>? QueryOverride;
    public bool Resolved;
    public int QueryLength = 4;

    public string? InstanceBase => Resolved ? @"ACPI\PNP0C14\FAKE" : null;

    public bool Resolve(Guid probeGuid, int probeInstance)
    {
        Log.Add(("probe", probeGuid, probeInstance, 0));
        Resolved = true;
        return true;
    }

    public byte[] Query(Guid guid, int instance)
    {
        var v = QueryOverride?.Invoke(guid, instance) ?? Values.GetValueOrDefault((guid, instance));
        Log.Add(("query", guid, instance, v));
        var data = new byte[QueryLength];
        BitConverter.GetBytes(v).AsSpan(0, Math.Min(4, QueryLength)).CopyTo(data);
        return data;
    }

    public void Set(Guid guid, int instance, ReadOnlySpan<byte> data)
    {
        var v = data[0];
        Log.Add(("set", guid, instance, v));
        Values[(guid, instance)] = OnSetStores?.Invoke(guid, instance, v) ?? v;
    }

    public IEnumerable<(Guid, int)> Touched => Log.Where(l => l.Op != "probe").Select(l => (l.Guid, l.Instance));
    public List<(string Op, Guid Guid, int Instance, int Value)> Sets => Log.Where(l => l.Op == "set").ToList();

    public void Dispose() { }
}

internal sealed class FakeEvents : IWmiEventSource
{
    public Action<byte[]>? Handler;
    public Guid? Guid;
    public void Subscribe(Guid eventGuid, Action<byte[]> onPayload) { Guid = eventGuid; Handler = onPayload; }
    public void Dispose() { }
}

internal sealed class FakeClock : IClock
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    public void Sleep(TimeSpan duration) => Now += duration;
    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class FakeProcesses : IProcessProbe
{
    public readonly HashSet<string> RunningNames = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string> Running(IEnumerable<string> names) => names.Where(RunningNames.Contains).ToList();
}

/// <summary>A battery that follows the fake firmware: with the forced-discharge bit set, Windows sees battery power.</summary>
internal sealed class FakeBattery(FakeTransport t) : IBatteryMonitor
{
    public bool ChargerPlugged = true;
    public bool Present = true;
    public int Percent = 80;
    public bool ForcedDischargeWorks = true;
    public int FullMwh = 50000;

    private bool Forced => ForcedDischargeWorks && (t.Values.GetValueOrDefault((SafetyRules.MsiAp, 0)) & 1) != 0;

    public BatterySample Read()
    {
        var ac = ChargerPlugged && !Forced;
        var rate = ac ? (Percent < 100 ? 20000 : 0) : -30000;
        return new BatterySample(ac, Present, Percent, ac && Percent < 100, rate, FullMwh * Percent / 100, FullMwh);
    }
}

internal sealed class FakePolicy : IPowerPolicy
{
    public CriticalBatteryPolicy? Value = new(5, 2);
    public CriticalBatteryPolicy? ReadCriticalBattery() => Value;
}

internal sealed class FakeLoad : ILoadGenerator
{
    public LoadLevel? Running;
    public bool Paused { get; set; }
    public int Starts;
    public void Start(LoadLevel level) { Running = level; Starts++; }
    public void Stop() { Running = null; Paused = false; }
}

internal sealed class FakeKeepAwake : IKeepAwake
{
    public bool Held;
    public void Acquire(string reason) => Held = true;
    public void Release() => Held = false;
}

internal sealed class FakeCameras(Func<int> count) : ICameraProbe
{
    public int PresentCameraCount() => count();
}

internal sealed class Rig
{
    public required MsiBroker Broker;
    public required FakeTransport Transport;
    public required FakeEvents Events;
    public required MemorySnapshotStore Snapshots;
    public required MemoryCheckStore Checks;
    public required FakeProcesses Processes;
    public required FakeClock Clock;
    public required AppSettings Settings;
    public readonly List<string> LogLines = new();

    private FakeBattery? _battery;
    public FakeBattery Battery => _battery ??= new FakeBattery(Transport);
    public FakeLoad Load { get; } = new();

    public CheckEnvironment Env => new()
    {
        Battery = Battery,
        Load = Load,
        Cameras = new FakeCameras(() => (Transport.Values.GetValueOrDefault((SafetyRules.MsiDevice, 0)) & 0x02) != 0 ? 1 : 0),
    };

    /// <summary>Marks checks as passed for the current EC firmware, as if the user had run them.</summary>
    public void Pass(params string[] ids)
    {
        foreach (var id in ids) Checks.Save(new CheckResult(id, true, "test", Broker.EcFirmware, Clock.Now));
    }
}

internal static class Shibela
{
    public const string Board = "MS-158L";
    public const string Ec = "158LEMS1.106";

    public static string ProfileJson()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "profiles", "msi-ms-158l.json")))
            dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine(dir ?? throw new FileNotFoundException("profiles dir"), "profiles", "msi-ms-158l.json"));
    }

    public static CompiledProfile Profile() => CompiledProfile.From(ProfileLoader.Parse(ProfileJson()));

    public static readonly byte[] CpuThresholds = [55, 64, 73, 76, 82, 88];
    public static readonly byte[] CpuSpeeds = [38, 43, 48, 54, 60, 70];
    public const byte CpuSpeedLast = 85;

    /// <summary>The values read live on Shibela (MS-158L), plus EC info and the other bytes the features read.</summary>
    public static void Seed(FakeTransport t)
    {
        for (var i = 0; i < 6; i++) t.Values[(SafetyRules.MsiCpu, 5 + i)] = CpuThresholds[i];
        for (var i = 0; i < 6; i++) t.Values[(SafetyRules.MsiCpu, 11 + i)] = CpuSpeeds[i];
        t.Values[(SafetyRules.MsiCpu, 17)] = CpuSpeedLast;
        byte[] gpuT = [55, 60, 65, 70, 75, 80];
        byte[] gpuS = [0, 43, 48, 54, 60, 70];
        for (var i = 0; i < 6; i++) t.Values[(SafetyRules.MsiVga, 5 + i)] = gpuT[i];
        for (var i = 0; i < 6; i++) t.Values[(SafetyRules.MsiVga, 11 + i)] = gpuS[i];
        t.Values[(SafetyRules.MsiVga, 17)] = 85;

        for (var i = 0; i < Ec.Length; i++) t.Values[(SafetyRules.MsiSoftware, 6 + i)] = Ec[i];
        t.Values[(SafetyRules.MsiSystem, 7)] = 0xC0;  // balanced
        t.Values[(SafetyRules.MsiSystem, 9)] = 0x0D;  // auto, with unrelated low bits set
        t.Values[(SafetyRules.MsiDevice, 0)] = 0x0B;  // webcam on, other bits set
        t.Values[(SafetyRules.MsiDevice, 1)] = 0x02;  // webcam switchable
        t.Values[(SafetyRules.MsiAp, 0)] = 0x80;      // forced discharge clear, an unrelated bit set
        t.Values[(SafetyRules.MsiCpu, 1)] = 60;
    }

    public static Rig Create(bool experimental = false, string board = Board, bool start = false)
    {
        var t = new FakeTransport();
        Seed(t);
        var settings = new AppSettings { ExperimentalControlsForBoard = experimental ? Board : null };
        var rig = new Rig
        {
            Transport = t,
            Events = new FakeEvents(),
            Snapshots = new MemorySnapshotStore(),
            Checks = new MemoryCheckStore(),
            Processes = new FakeProcesses(),
            Clock = new FakeClock(),
            Settings = settings,
            Broker = null!,
        };
        rig.Broker = new MsiBroker(Profile(), board, t, new BrokerServices
        {
            Events = rig.Events,
            Settings = () => settings,
            Snapshots = rig.Snapshots,
            Checks = rig.Checks,
            Processes = rig.Processes,
            Clock = rig.Clock,
        });
        rig.Broker.Log += rig.LogLines.Add;
        if (start) rig.Broker.Start();
        return rig;
    }
}
