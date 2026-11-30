using System.Text.Json;
using System.Text.Json.Serialization;
using HHelper.Core.Broker;
using HHelper.Core.Platform;

namespace HHelper.Core.Calibration;

public enum CalibrationState
{
    Idle,
    Charge,
    ChargeStalled,
    Settle,
    Discharge,
    Recharge,
    Done,
    Aborted,
}

/// <summary>User parameters (spec part 2, 4.2).</summary>
public sealed record CalibrationParameters(
    int FloorPercent = 8,
    LoadLevel Load = LoadLevel.Medium,
    bool CoolingAssist = true,
    int CpuTempLimitC = 90,
    bool QuietRecharge = false)
{
    public string? Validate()
        => FloorPercent is < 5 or > 15 ? "The floor must be between 5 and 15 %."
         : CpuTempLimitC is < 80 or > 95 ? "The CPU temperature limit must be between 80 and 95 °C."
         : null;
}

/// <summary>The run record: the source of truth on disk (4.6). Flushed on every change of state and every minute.</summary>
public sealed class CalibrationRecord
{
    public DateTimeOffset StartedAt { get; set; }
    public CalibrationParameters Parameters { get; set; } = new();
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CalibrationState State { get; set; }
    public DateTimeOffset StateSince { get; set; }
    public byte ForcedDischargeByte { get; set; }
    public byte? PerformanceByte { get; set; }
    public byte? FanModeByte { get; set; }
    public bool TemporaryCurveApplied { get; set; }
    public bool PerformanceChanged { get; set; }
    public bool FanModeChanged { get; set; }
    public int? LastPercent { get; set; }
    public DateTimeOffset? LastGainAt { get; set; }
    public DateTimeOffset? LastReassertAt { get; set; }
    public List<DateTimeOffset> Reasserts { get; set; } = new();
    public DateTimeOffset? DischargeStartedAt { get; set; }
    public int? DischargeStartPercent { get; set; }
    public string? Message { get; set; }
}

public interface ICalibrationStore
{
    CalibrationRecord? Load();
    void Save(CalibrationRecord record);
    void Delete();
}

public sealed class FileCalibrationStore(string path) : ICalibrationStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "H-Helper", "calibration-run.json");

    public CalibrationRecord? Load()
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<CalibrationRecord>(File.ReadAllText(path), Options); }
        catch (JsonException) { return null; }
    }

    public void Save(CalibrationRecord record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, record, Options);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

public sealed class MemoryCalibrationStore : ICalibrationStore
{
    public CalibrationRecord? Record;
    public CalibrationRecord? Load() => Record is null ? null : JsonSerializer.Deserialize<CalibrationRecord>(JsonSerializer.Serialize(Record));
    public void Save(CalibrationRecord record) => Record = JsonSerializer.Deserialize<CalibrationRecord>(JsonSerializer.Serialize(record));
    public void Delete() => Record = null;
}

/// <summary>What the UI shows.</summary>
public sealed record CalibrationStatus(
    CalibrationState State,
    string Message,
    int? Percent,
    TimeSpan? DischargeEstimate,
    DateTimeOffset? StartedAt,
    bool LoadPaused,
    CalibrationParameters? Parameters);

/// <summary>
/// Battery calibration (spec part 2, section 4), phase W: the forced-discharge flag through WMI,
/// an artificial CPU load, a minimum-percent floor, and Windows' critical-battery protection left on.
/// Drive it by calling <see cref="Tick"/> every few seconds from one thread.
/// </summary>
public sealed class CalibrationRunner
{
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StallTime = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan ReassertInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SmoothingWindow = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private readonly MsiBroker _broker;
    private readonly IBatteryMonitor _battery;
    private readonly IPowerPolicy _policy;
    private readonly ILoadGenerator _load;
    private readonly IKeepAwake _keepAwake;
    private readonly ICalibrationStore _store;
    private readonly IClock _clock;
    private readonly Queue<(DateTimeOffset At, int RateMw)> _rates = new();
    private CalibrationRecord? _record;
    private string _lastMessage = "No calibration has run in this session.";
    private CalibrationState _lastState = CalibrationState.Idle;

    public CalibrationRunner(MsiBroker broker, IBatteryMonitor battery, IPowerPolicy policy, ILoadGenerator load,
        IKeepAwake keepAwake, ICalibrationStore store, IClock clock)
    {
        _broker = broker;
        _battery = battery;
        _policy = policy;
        _load = load;
        _keepAwake = keepAwake;
        _store = store;
        _clock = clock;
    }

    /// <summary>Raised for every log line (also forwarded to the broker log).</summary>
    public event Action<string>? Log;

    public bool Active { get { lock (_lock) return _record is not null; } }

    /// <summary>
    /// Run on every start of the privileged component (4.6): restore an interrupted run from its
    /// record, otherwise make sure the forced-discharge flag is clear (check B1).
    /// </summary>
    public void Recover()
    {
        lock (_lock)
        {
            var leftover = _store.Load();
            if (leftover is not null)
            {
                _record = leftover;
                Say("The last battery calibration was interrupted. Restoring the settings it changed.");
                RestoreLocked("interrupted", CalibrationState.Aborted);
                return;
            }
            try { _broker.RunCheck(CheckIds.B1); }
            catch (Exception e) { Say($"Could not check the forced-discharge flag: {e.Message}"); }
        }
    }

    /// <summary>Precheck (4.4). Throws <see cref="WriteRefusedException"/> with the reason when the run cannot start.</summary>
    public void Start(CalibrationParameters parameters)
    {
        lock (_lock)
        {
            if (_record is not null) throw new WriteRefusedException("A calibration is already running.");
            if (parameters.Validate() is { } bad) throw new WriteRefusedException(bad);
            _broker.Require(Feature.Calibration);

            var b = _battery.Read();
            if (!b.Present) throw new WriteRefusedException("No battery found.");
            if (!b.AcOnline) throw new WriteRefusedException("Plug in the charger first.");

            var policy = _policy.ReadCriticalBattery()
                ?? throw new WriteRefusedException("Could not read Windows' critical battery settings.");
            if (!policy.DoesSomething)
                throw new WriteRefusedException("Windows' critical battery action is \"Do nothing\". Set it to hibernate or shut down in the power plan first; H-Helper never changes it.");
            if (policy.Level >= parameters.FloorPercent)
                throw new WriteRefusedException($"Windows' critical battery level ({policy.Level} %) must be below the floor ({parameters.FloorPercent} %). Lower it in the power plan or raise the floor.");

            var fan = _broker.GetFanMode();
            if (fan.Mode == FanMode.Custom)
                throw new WriteRefusedException("A custom fan curve is active. Switch the fan mode back to Auto before calibrating.");

            var ap = _broker.ReadForcedDischargeByte();
            if (_broker.ForcedDischargeBitSet(ap))
                throw new WriteRefusedException("The forced-discharge flag is already set. Restart H-Helper so check B1 clears it.");

            var now = _clock.Now;
            _record = new CalibrationRecord
            {
                StartedAt = now,
                Parameters = parameters,
                ForcedDischargeByte = ap,
                PerformanceByte = _broker.GetPerformanceMode().Raw,
                FanModeByte = fan.Raw,
                LastPercent = b.Percent,
                LastGainAt = now,
            };
            _rates.Clear();
            _keepAwake.Acquire("H-Helper battery calibration");
            Enter(CalibrationState.Charge, "Charging to 100 %.");
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (_record is null) return;
            Say("Calibration cancelled.");
            RestoreLocked("cancelled", CalibrationState.Aborted);
        }
    }

    /// <summary>After a charge stall (a charge limit is probably active): continue from the current level.</summary>
    public void ContinueFromStall()
    {
        lock (_lock)
        {
            if (_record?.State != CalibrationState.ChargeStalled) return;
            Enter(CalibrationState.Settle, "Continuing below 100 % as requested. Settling for 60 s.");
        }
    }

    public CalibrationStatus GetStatus()
    {
        lock (_lock)
        {
            var b = SafeRead();
            return new CalibrationStatus(
                _record?.State ?? _lastState,
                _record?.Message ?? _lastMessage,
                b?.Percent,
                _record?.State == CalibrationState.Discharge ? Estimate(b) : null,
                _record?.StartedAt,
                _load.Paused,
                _record?.Parameters);
        }
    }

    /// <summary>Advances the state machine (4.4). Call every ~5 s from one thread.</summary>
    public void Tick()
    {
        lock (_lock)
        {
            if (_record is null) return;
            try { TickLocked(); }
            catch (Exception e)
            {
                Say($"Calibration stopped: {e.Message}");
                RestoreLocked(e.Message, CalibrationState.Aborted);
            }
        }
    }

    private void TickLocked()
    {
        var r = _record!;
        var now = _clock.Now;
        var b = _battery.Read();
        switch (r.State)
        {
            case CalibrationState.Charge:
                if (b.Percent >= 100 || (b.AcOnline && !b.Charging && b.Percent >= 99))
                {
                    Enter(CalibrationState.Settle, "Fully charged. Settling for 60 s.");
                    break;
                }
                if (b.Percent > (r.LastPercent ?? 0)) { r.LastPercent = b.Percent; r.LastGainAt = now; }
                if (now - (r.LastGainAt ?? now) >= StallTime)
                    Enter(CalibrationState.ChargeStalled,
                        $"The battery has not charged past {b.Percent} % for 20 minutes. A charge limit is probably active, which H-Helper cannot lift yet. Continue from here, or cancel.");
                break;

            case CalibrationState.ChargeStalled:
                break;

            case CalibrationState.Settle:
                if (now - r.StateSince >= SettleTime) BeginDischarge(b);
                break;

            case CalibrationState.Discharge:
                TickDischarge(r, b, now);
                break;

            case CalibrationState.Recharge:
                if (b.Percent >= 100 || (b.AcOnline && !b.Charging && b.Percent >= 99))
                {
                    Say("Recharged. Calibration complete.");
                    RestoreLocked(null, CalibrationState.Done);
                }
                break;
        }
        if (_record is not null) _store.Save(_record);
    }

    private void BeginDischarge(BatterySample start)
    {
        var r = _record!;
        Say("Starting forced discharge on AC.");
        _broker.WriteForcedDischarge(r.ForcedDischargeByte, on: true);
        if (!_broker.WaitFor(_battery, s => !s.AcOnline && s.RateMw < 0, ConfirmTimeout))
            throw new InvalidOperationException("The EC did not accept forced discharge (Windows still reports AC power).");

        if (r.Parameters.CoolingAssist)
        {
            if (_broker.Status(Feature.PerformanceMode).Available)
            {
                r.PerformanceChanged = true;
                _store.Save(r);
                _broker.SetPerformanceModeUnchecked("turbo");
            }
            else Say("Cooling assist: performance mode is not available, leaving it as is.");

            if (_broker.Status(Feature.FanCurve).Available)
            {
                r.TemporaryCurveApplied = true;
                r.FanModeChanged = true;
                _store.Save(r);
                foreach (var fan in _broker.Fans)
                {
                    var factory = _broker.EnsureSnapshot(fan);
                    _broker.ApplyCurveUnchecked(fan, Enumerable.Repeat(factory.Speeds[^1], factory.Speeds.Count).ToArray());
                }
            }
            else Say("Cooling assist: custom fan curves are not available, the fans stay on their own curve.");
        }

        if (r.Parameters.Load != LoadLevel.Off) _load.Start(r.Parameters.Load);
        r.DischargeStartedAt = _clock.Now;
        r.DischargeStartPercent = start.Percent;
        r.LastReassertAt = _clock.Now;
        Enter(CalibrationState.Discharge, $"Discharging to {r.Parameters.FloorPercent} %.");
    }

    private void TickDischarge(CalibrationRecord r, BatterySample b, DateTimeOffset now)
    {
        if (b.RateMw < 0)
        {
            _rates.Enqueue((now, b.RateMw));
            while (_rates.Count > 0 && now - _rates.Peek().At > SmoothingWindow) _rates.Dequeue();
        }

        if (b.Percent <= r.Parameters.FloorPercent)
        {
            BeginRecharge();
            return;
        }

        var temp = _broker.TryRead("cpu.temperature");
        if (temp is int t)
        {
            if (!_load.Paused && t > r.Parameters.CpuTempLimitC) { _load.Paused = true; Say($"CPU at {t} °C, pausing the load."); }
            else if (_load.Paused && t <= r.Parameters.CpuTempLimitC - 10) { _load.Paused = false; Say($"CPU at {t} °C, resuming the load."); }
        }

        if (now - (r.LastReassertAt ?? now) >= ReassertInterval)
        {
            r.LastReassertAt = now;
            var current = _broker.ReadForcedDischargeByte();
            if (!_broker.ForcedDischargeBitSet(current))
            {
                if (!b.AcOnline)
                    throw new InvalidOperationException("The charger was unplugged.");
                r.Reasserts.RemoveAll(at => now - at > TimeSpan.FromMinutes(10));
                r.Reasserts.Add(now);
                Say("The forced-discharge flag was cleared by something else; setting it again.");
                if (r.Reasserts.Count >= 3)
                    throw new InvalidOperationException("Something keeps clearing the forced-discharge flag (3 times in 10 minutes).");
                _broker.WriteForcedDischarge(r.ForcedDischargeByte, on: true);
            }
            var est = Estimate(b);
            r.Message = $"Discharging to {r.Parameters.FloorPercent} %, now {b.Percent} %{(est is TimeSpan e ? $", about {Format(e)} left" : "")}.";
        }
    }

    private void BeginRecharge()
    {
        var r = _record!;
        _load.Stop();
        _broker.WriteForcedDischarge(r.ForcedDischargeByte, on: false);
        if (!_broker.WaitFor(_battery, s => s.AcOnline, ConfirmTimeout))
            throw new InvalidOperationException("Windows did not report AC power after clearing the forced-discharge flag.");

        RestoreCooling(r);
        if (r.Parameters.QuietRecharge)
        {
            if (_broker.Status(Feature.PerformanceMode).Available)
            {
                r.PerformanceChanged = true;
                _store.Save(r);
                _broker.SetPerformanceModeUnchecked("eco");
            }
            if (_broker.Status(Feature.FanModeSilent).Available)
            {
                r.FanModeChanged = true;
                _store.Save(r);
                _broker.SetFanModeBits(FanMode.Silent);
            }
        }
        Enter(CalibrationState.Recharge, "Floor reached. Recharging to 100 %.");
    }

    private void RestoreCooling(CalibrationRecord r)
    {
        if (r.TemporaryCurveApplied)
        {
            _broker.RestoreFactoryFans();
            r.TemporaryCurveApplied = false;
        }
        if (r.FanModeChanged && r.FanModeByte is byte fm) _broker.RestoreFanModeByte(fm);
        if (r.PerformanceChanged && r.PerformanceByte is byte pb) _broker.SetPerformanceRawUnchecked(pb);
        r.FanModeChanged = false;
        r.PerformanceChanged = false;
        _store.Save(r);
    }

    /// <summary>Restore (4.4): every step runs even if an earlier one fails.</summary>
    private void RestoreLocked(string? reason, CalibrationState final)
    {
        var r = _record!;
        Step("stop the load", () => _load.Stop());
        Step("clear the forced-discharge flag", () =>
        {
            var current = _broker.ReadForcedDischargeByte();
            if (_broker.ForcedDischargeBitSet(current)) _broker.WriteForcedDischarge(r.ForcedDischargeByte, on: false);
        });
        Step("restore the fan curve", () => { if (r.TemporaryCurveApplied) _broker.RestoreFactoryFans(); });
        Step("restore the fan mode", () => { if (r.FanModeChanged && r.FanModeByte is byte fm) _broker.RestoreFanModeByte(fm); });
        Step("restore the performance mode", () => { if (r.PerformanceChanged && r.PerformanceByte is byte pb) _broker.SetPerformanceRawUnchecked(pb); });
        Step("release the keep-awake request", () => _keepAwake.Release());
        Step("delete the run record", () => _store.Delete());
        _lastState = final;
        _lastMessage = reason is null ? "Calibration complete." : $"Calibration stopped: {reason}.";
        _record = null;
        _rates.Clear();
    }

    private void Step(string what, Action action)
    {
        try { action(); }
        catch (Exception e) { Say($"Could not {what}: {e.Message}"); }
    }

    private void Enter(CalibrationState state, string message)
    {
        var r = _record!;
        r.State = state;
        r.StateSince = _clock.Now;
        r.Message = message;
        _store.Save(r);
        Say(message);
    }

    private void Say(string message)
    {
        Log?.Invoke(message);
        _broker.Write($"Calibration: {message}");
    }

    private BatterySample? SafeRead()
    {
        try { return _battery.Read(); } catch (Exception) { return null; }
    }

    /// <summary>Time to the floor from the discharge rate smoothed over 5 minutes (4.2).</summary>
    private TimeSpan? Estimate(BatterySample? b)
    {
        if (b is null || _record is null || _rates.Count < 2 || b.FullMwh <= 0) return null;
        var rate = -_rates.Average(x => x.RateMw);
        if (rate <= 0) return null;
        var floorMwh = b.FullMwh * _record.Parameters.FloorPercent / 100.0;
        var left = b.RemainingMwh - floorMwh;
        return left <= 0 ? TimeSpan.Zero : TimeSpan.FromHours(left / rate);
    }

    private static string Format(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";
}
