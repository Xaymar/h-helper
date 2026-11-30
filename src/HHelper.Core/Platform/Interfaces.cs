namespace HHelper.Core.Platform;

/// <summary>A Windows battery reading. RateMw is negative while discharging.</summary>
public sealed record BatterySample(
    bool AcOnline,
    bool Present,
    int Percent,
    bool Charging,
    int RateMw,
    int RemainingMwh,
    int FullMwh);

public interface IBatteryMonitor
{
    BatterySample Read();
}

/// <summary>Windows' critical battery level and action for the battery (DC) side of the active power plan.</summary>
public sealed record CriticalBatteryPolicy(int Level, int Action)
{
    /// <summary>Windows "critical battery action": 0 = do nothing, 1 = sleep, 2 = hibernate, 3 = shut down.</summary>
    public bool DoesSomething => Action != 0;
}

public interface IPowerPolicy
{
    CriticalBatteryPolicy? ReadCriticalBattery();
}

/// <summary>Keeps the system from sleeping while held (the display may still turn off).</summary>
public interface IKeepAwake
{
    void Acquire(string reason);
    void Release();
}

public enum LoadLevel
{
    Off,
    Low,
    Medium,
    High,
}

/// <summary>Artificial CPU load (spec part 2, 4.5).</summary>
public interface ILoadGenerator
{
    void Start(LoadLevel level);
    bool Paused { get; set; }
    void Stop();
}

public interface ICameraProbe
{
    /// <summary>Number of present camera devices Windows knows about.</summary>
    int PresentCameraCount();
}

public interface IProcessProbe
{
    /// <summary>Names (without .exe) from <paramref name="names"/> that are running now.</summary>
    IReadOnlyList<string> Running(IEnumerable<string> names);
}

public interface IClock
{
    DateTimeOffset Now { get; }
    void Sleep(TimeSpan duration);
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
    public void Sleep(TimeSpan duration) => Thread.Sleep(duration);
}

public sealed class SystemProcessProbe : IProcessProbe
{
    public IReadOnlyList<string> Running(IEnumerable<string> names)
        => names.Where(n =>
        {
            var procs = System.Diagnostics.Process.GetProcessesByName(n);
            foreach (var p in procs) p.Dispose();
            return procs.Length > 0;
        }).ToList();
}

/// <summary>Below-normal priority worker threads running a floating-point loop in 100 ms slices.</summary>
public sealed class CpuLoadGenerator : ILoadGenerator
{
    private readonly List<Thread> _threads = new();
    private volatile bool _stop;
    private volatile bool _paused;

    public bool Paused { get => _paused; set => _paused = value; }

    public void Start(LoadLevel level)
    {
        Stop();
        var cpus = Environment.ProcessorCount;
        var count = level switch
        {
            LoadLevel.High => cpus,
            LoadLevel.Medium => Math.Max(1, cpus / 2),
            LoadLevel.Low => Math.Max(1, cpus / 4),
            _ => 0,
        };
        _stop = false;
        _paused = false;
        for (var i = 0; i < count; i++)
        {
            var t = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = $"H-Helper load {i}" };
            _threads.Add(t);
            t.Start();
        }
    }

    public void Stop()
    {
        _stop = true;
        foreach (var t in _threads) t.Join(TimeSpan.FromSeconds(2));
        _threads.Clear();
    }

    private void Work()
    {
        var x = 1.0001;
        while (!_stop)
        {
            if (_paused) { Thread.Sleep(100); continue; }
            var until = Environment.TickCount64 + 100;
            while (Environment.TickCount64 < until)
                for (var i = 0; i < 10_000; i++) x = Math.Sqrt(x * 1.0000001 + i) % 1000.0 + 1.0;
        }
        GC.KeepAlive(x);
    }
}
