using HHelper.Core.Broker;
using HHelper.Core.Calibration;
using HHelper.Core.Lighting;
using HHelper.Core.Platform;
using HHelper.Core.Profiles;
using HHelper.Core.Settings;
using HHelper.Core.Wmi;
using Microsoft.Win32;

namespace HHelper.App;

/// <summary>
/// Owns the broker, the keyboard lighting, the calibration runner and the single telemetry poll
/// thread (spec 5.2: never poll from more than one thread; 2 s while a window is open, 30 s otherwise).
/// </summary>
internal sealed class HardwareHost : IDisposable
{
    private static readonly TimeSpan FastInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SlowInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CalibrationTick = TimeSpan.FromSeconds(5);

    private readonly SettingsStore _settingsStore;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ICheckStore _checks = new FileCheckStore(FileCheckStore.DefaultPath);
    private Thread? _thread;
    private System.Threading.Timer? _calibrationTimer;
    private volatile bool _stop;
    private volatile bool _uiAttached;
    private volatile bool _diagnosticsPending = true;
    private bool _systemEventsHooked;

    public HardwareHost(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        Settings = settingsStore.Load();
    }

    public AppSettings Settings { get; }
    public SystemIdentity? Identity { get; private set; }
    public MsiBroker? Broker { get; private set; }
    public KeyboardLighting? Lighting { get; private set; }
    public CalibrationRunner? Calibration { get; private set; }
    public IBatteryMonitor Battery { get; } = new WindowsBatteryMonitor();
    public CheckEnvironment? CheckEnvironment { get; private set; }

    /// <summary>One line describing why hardware access is or is not active.</summary>
    public string Status { get; private set; } = "Not started";

    public Telemetry? LastTelemetry { get; private set; }
    public Diagnostics? LastDiagnostics { get; private set; }

    public event Action<Telemetry>? TelemetryUpdated;
    public event Action<Diagnostics>? DiagnosticsUpdated;
    public event Action<MsiEvent>? EventLogged;
    public event Action<string>? Message;

    public void SaveSettings() => _settingsStore.Save(Settings);

    /// <summary>
    /// Model gate, broker start, lighting, calibration recovery and the poll thread. Never throws;
    /// failures end up in <see cref="Status"/>.
    /// </summary>
    /// <param name="interactive">False for the read-only report and the boot check: no polling, lighting, timers or power events.</param>
    /// <param name="bootCheck">Run as SYSTEM at boot: never restore fan curves from Start (the user's session decides).</param>
    public void Start(bool interactive = true, bool bootCheck = false)
    {
        Identity = SystemInfo.Read();
        var profile = ProfileLoader.FindMatch(ProfileLoader.LoadBuiltIn(), Identity.BaseBoardProduct);
        if (profile is null)
        {
            Status = $"Unsupported model (board '{Identity.BaseBoardProduct ?? "unknown"}'). Nothing is read or written.";
            return;
        }

        var transport = new Win32WmiTransport(Settings.WmiInstanceBaseOverride);
        var bootSettings = new AppSettings { KeepFanCurveOnExit = true };
        var broker = new MsiBroker(profile, Identity.BaseBoardProduct!, transport, new BrokerServices
        {
            Events = interactive ? new Win32WmiEventSource() : null,
            Settings = bootCheck ? () => bootSettings : () => Settings,
            Snapshots = new FileSnapshotStore(FileSnapshotStore.DefaultDirectory),
            Checks = _checks,
            Processes = new SystemProcessProbe(),
            Clock = SystemClock.Instance,
            ReadGraphicsVariable = () => profile.Source.Graphics is { } g ? FirmwareVariables.TryRead(g.UefiVariable, Guid.Parse(g.UefiGuid)) : null,
        });
        broker.Log += m => Message?.Invoke(m);
        broker.EventReceived += e =>
        {
            EventLogged?.Invoke(e);
            if (e.Group is not null) { _diagnosticsPending = true; _wake.Set(); }
        };

        try
        {
            broker.Start();
        }
        catch (WmiException e) when (e.IsAccessDenied)
        {
            broker.Dispose();
            Status = "Access denied by the MSI WMI blocks. Run H-Helper as administrator; if that is not enough, SYSTEM may be needed (spec Q2).";
            return;
        }
        catch (Exception e)
        {
            broker.Dispose();
            Status = $"Could not start hardware access: {e.Message}";
            return;
        }

        Broker = broker;
        Status = $"{profile.DisplayName} ({Identity.BaseBoardProduct}), profile {profile.Id}";

        var load = new CpuLoadGenerator();
        CheckEnvironment = new CheckEnvironment { Battery = Battery, Load = load, Cameras = new WindowsCameraProbe() };
        if (profile.Source.ForcedDischarge is not null)
        {
            Calibration = new CalibrationRunner(broker, Battery, new WindowsPowerPolicy(), load, new WindowsKeepAwake(),
                new FileCalibrationStore(FileCalibrationStore.DefaultPath), SystemClock.Instance);
            Calibration.Log += m => Message?.Invoke(m);
        }

        if (!interactive && !bootCheck)
        {
            // Read-only report: no hardware writes beyond Start's own recovery. R1 only sends the two queries.
            StartLighting(profile, broker);
            return;
        }

        // Part 2, 4.6: restore an interrupted calibration, otherwise check B1 (clears a leftover flag).
        try { Calibration?.Recover(); }
        catch (Exception e) { Message?.Invoke($"Calibration recovery failed: {e.Message}"); }
        if (!interactive) return;

        StartLighting(profile, broker);

        _calibrationTimer = new System.Threading.Timer(_ => Calibration?.Tick(), null, CalibrationTick, CalibrationTick);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _systemEventsHooked = true;
        ApplyPowerSourceMode();

        _thread = new Thread(PollLoop) { IsBackground = true, Name = "H-Helper telemetry" };
        _thread.Start();
    }

    private void StartLighting(CompiledProfile profile, MsiBroker broker)
    {
        if (profile.Source.KeyboardRgb is null) return;
        Lighting = new KeyboardLighting(profile, new WindowsHidLocator(), new FileLightingStateStore(FileLightingStateStore.DefaultPath),
            _checks, new SystemProcessProbe(), () => broker.ExperimentalEnabled, SystemClock.Instance);
        Lighting.Log += m => Message?.Invoke(m);
        try
        {
            if (!Lighting.Start()) Message?.Invoke("Keyboard lighting controller not found.");
        }
        catch (Exception e) { Message?.Invoke($"Keyboard lighting is not available: {e.Message}"); }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.StatusChange:
                ApplyPowerSourceMode();
                break;
            case PowerModes.Resume:
                Task.Run(() => Lighting?.Reapply());
                ApplyPowerSourceMode();
                break;
        }
    }

    /// <summary>Per power source performance mode (part 2, 2.1). Off unless the user picked modes; skipped while calibrating.</summary>
    public void ApplyPowerSourceMode()
    {
        if (Broker is not { } broker || Calibration?.Active == true) return;
        Task.Run(() =>
        {
            try
            {
                var mode = Battery.Read().AcOnline ? Settings.AcPerformanceMode : Settings.BatteryPerformanceMode;
                if (mode is null || !broker.Status(Feature.PerformanceMode).Available) return;
                if (broker.GetPerformanceMode().Name == mode) return;
                broker.SetPerformanceMode(mode);
            }
            catch (Exception e) { Message?.Invoke($"Switching the performance mode for the power source failed: {e.Message}"); }
        });
    }

    public void SetUiAttached(bool attached)
    {
        _uiAttached = attached;
        _wake.Set();
    }

    public void RequestDiagnostics()
    {
        _diagnosticsPending = true;
        _wake.Set();
    }

    private void PollLoop()
    {
        while (!_stop)
        {
            try
            {
                if (_diagnosticsPending)
                {
                    _diagnosticsPending = false;
                    LastDiagnostics = Broker!.GetDiagnostics();
                    DiagnosticsUpdated?.Invoke(LastDiagnostics);
                }
                LastTelemetry = Broker!.GetTelemetry();
                TelemetryUpdated?.Invoke(LastTelemetry);
            }
            catch (Exception e)
            {
                Message?.Invoke($"Telemetry read failed: {e.Message}");
            }
            _wake.WaitOne(_uiAttached ? FastInterval : SlowInterval);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (_systemEventsHooked) SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _calibrationTimer?.Dispose();
        _thread?.Join(TimeSpan.FromSeconds(5));
        // A running calibration is cancelled on a normal exit, so nothing is left in forced discharge.
        try { Calibration?.Cancel(); } catch (Exception) { /* the run record stays for the next start */ }
        Lighting?.Dispose();
        if (Broker is { } b)
        {
            try { b.OnExit(); } catch (Exception) { /* best effort; the snapshot stays on disk for next start */ }
            b.Dispose();
        }
        _wake.Dispose();
    }
}
