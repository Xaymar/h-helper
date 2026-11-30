using HHelper.Core.Platform;

namespace HHelper.Core.Broker;

/// <summary>What the consent checks need besides the broker.</summary>
public sealed class CheckEnvironment
{
    public required IBatteryMonitor Battery { get; init; }
    public required ILoadGenerator Load { get; init; }
    public required ICameraProbe Cameras { get; init; }
}

/// <summary>First-use verification checks for the hardware features (spec part 2, section 6).</summary>
public sealed partial class MsiBroker
{
    /// <summary>
    /// Runs one check and stores the result. Read-only checks (P1, F1, B1) need nothing else.
    /// Checks that change state need the user's consent (the UI asks first), the experimental
    /// switch, no MSI Center, and an environment; they always restore what they changed.
    /// </summary>
    public CheckResult RunCheck(string id, CheckEnvironment? env = null)
    {
        if (!CheckIds.ReadOnly.Contains(id))
        {
            if (Experimental() is { } off) throw new WriteRefusedException(off.Reason!);
            if (ControlConflict() is { } conflict && id != CheckIds.C1) throw new WriteRefusedException(conflict.Reason!);
            if (env is null) throw new ArgumentNullException(nameof(env), $"Check {id} needs a check environment.");
        }

        var (passed, detail) = id switch
        {
            CheckIds.P1 => CheckP1(),
            CheckIds.F1 => CheckF1(),
            CheckIds.B1 => CheckB1(clearIfSet: true),
            CheckIds.P2 => CheckP2(env!),
            CheckIds.F2 => CheckF2(),
            CheckIds.F3 => CheckF3(),
            CheckIds.C1 => CheckC1(env!),
            CheckIds.B2 => CheckB2(env!),
            _ => throw new ArgumentException($"Check {id} is not a hardware check of the broker.", nameof(id)),
        };
        RecordCheck(id, passed, detail);
        return new CheckResult(id, passed, detail, _ecFirmware, _services.Clock.Now);
    }

    private (bool, string) CheckP1()
    {
        if (_profile.Source.Performance is null) return (false, "not on this model");
        var r = GetPerformanceMode();
        _perfUnknownThisSession = r.Name is null;
        return r.Name is null
            ? (false, $"performance byte reads {(r.Raw is byte b ? $"0x{b:X2}" : "nothing")}, not a known mode")
            : (true, $"0x{r.Raw:X2} = {r.Name}");
    }

    private (bool, string) CheckF1()
    {
        if (_profile.Source.FanMode is null || _profile.Source.FanCurves is null) return (false, "not on this model");
        if (Fans.Any(HasFanSnapshot) && Settings.KeepFanCurveOnExit && CheckPassed(CheckIds.F1))
            return (true, "custom curve kept from an earlier session; previous result kept");
        var problems = new List<string>();
        foreach (var fan in Fans)
        {
            var c = GetFanCurve(fan);
            var speeds = c.Speeds.Concat(c.SpeedLast is byte l ? [l] : []).ToList();
            if (speeds.Any(s => s > 100) || speeds.Zip(speeds.Skip(1)).Any(p => p.Second < p.First))
                problems.Add($"{fan} speeds [{string.Join(",", speeds)}] are not rising 0..100");
            if (c.Thresholds.Zip(c.Thresholds.Skip(1)).Any(p => p.Second <= p.First))
                problems.Add($"{fan} thresholds [{string.Join(",", c.Thresholds)}] are not rising");
        }
        var mode = GetFanMode();
        if (mode.Mode == FanMode.Custom) problems.Add($"fan mode 0x{mode.Raw:X2} already has the custom bit set");
        return problems.Count == 0 ? (true, $"tables rising, fan mode 0x{mode.Raw:X2}") : (false, string.Join("; ", problems));
    }

    /// <summary>B1: the forced-discharge flag must be clear; if a crash or another tool left it set, clear bit 0.</summary>
    internal (bool, string) CheckB1(bool clearIfSet)
    {
        if (_profile.Source.ForcedDischarge is null) return (false, "not on this model");
        var value = ReadForcedDischargeByte();
        if (!ForcedDischargeBitSet(value)) return (true, $"flag clear (byte 0x{value:X2})");
        if (!clearIfSet) return (false, $"flag set (byte 0x{value:X2})");
        try
        {
            WriteForcedDischarge(value, on: false);
            Write($"Warning: the forced-discharge flag was set (0x{value:X2}); cleared it.");
            return (true, $"flag was set (0x{value:X2}) and has been cleared");
        }
        catch (Exception e) { return (false, $"flag set (0x{value:X2}) and clearing failed: {e.Message}"); }
    }

    private (bool, string) CheckP2(CheckEnvironment env)
    {
        var original = GetPerformanceMode();
        if (original.Name is null) return (false, "P1 has not passed");
        try
        {
            SetPerformanceModeUnchecked("quiet");
            var quiet = MeasureUnderLoad(env, TimeSpan.FromSeconds(30));
            SetPerformanceModeUnchecked("turbo");
            _services.Clock.Sleep(TimeSpan.FromSeconds(5));
            var readBack = GetPerformanceMode();
            if (readBack.Name != "turbo") return (false, $"Turbo read back as {(readBack.Raw is byte b ? $"0x{b:X2}" : "nothing")}");
            var turbo = MeasureUnderLoad(env, TimeSpan.FromSeconds(30));
            var effect = turbo.Duty > quiet.Duty || turbo.Temp > quiet.Temp;
            var detail = $"quiet: duty {quiet.Duty:F0} %, {quiet.Temp:F0} °C; turbo: duty {turbo.Duty:F0} %, {turbo.Temp:F0} °C";
            return (effect, effect ? detail : detail + " (no difference)");
        }
        finally
        {
            TryRun("restore the performance mode", () => SetPerformanceModeUnchecked(original.Name));
        }
    }

    private (double Duty, double Temp) MeasureUnderLoad(CheckEnvironment env, TimeSpan duration)
    {
        env.Load.Start(LoadLevel.High);
        try
        {
            var samples = new List<(int Duty, int Temp)>();
            var end = _services.Clock.Now + duration;
            while (_services.Clock.Now < end)
            {
                _services.Clock.Sleep(TimeSpan.FromSeconds(2));
                if (_services.Clock.Now >= end - TimeSpan.FromSeconds(10) && TryRead("cpu.fanSpeed") is int d && TryRead("cpu.temperature") is int t)
                    samples.Add((d, t));
            }
            return samples.Count == 0 ? (0, 0) : (samples.Average(s => s.Duty), samples.Average(s => s.Temp));
        }
        finally { env.Load.Stop(); }
    }

    private (bool, string) CheckF2()
    {
        var fm = _profile.Source.FanMode!;
        var original = GetFanMode();
        if (original.Raw is not byte before) return (false, "fan mode not readable");
        if (original.Mode == FanMode.Custom) return (false, "a custom curve is active; return to Auto first");
        var mask = (byte)((1 << fm.AdvancedBit) | (1 << fm.AutoClearBit) | (1 << fm.SilentBit));
        try
        {
            SetFanModeBits(FanMode.Silent);
            var silent = GetFanMode();
            SetFanModeBits(FanMode.Auto);
            var auto = GetFanMode();
            var silentOk = silent.Mode == FanMode.Silent && silent.Raw is byte s && (s & ~mask) == (before & ~mask);
            var autoOk = auto.Mode == FanMode.Auto && auto.Raw is byte a && (a & ~mask) == (before & ~mask);
            var detail = $"start 0x{before:X2}, silent 0x{silent.Raw:X2}, auto 0x{auto.Raw:X2}";
            return (silentOk && autoOk, detail);
        }
        catch (Exception e) { return (false, e.Message); }
        finally
        {
            TryRun("restore the fan mode", () => RestoreFanModeByte(before));
        }
    }

    private (bool, string) CheckF3()
    {
        var original = GetFanMode();
        if (original.Mode == FanMode.Custom) return (false, "a custom curve is already active; return to Auto first");
        if (!CheckPassed(CheckIds.F1)) return (false, "F1 has not passed");
        var fan = Fans.First();
        var baseline = (Duty: TryRead("cpu.fanSpeed") ?? 0, Tach: GetTelemetry().CpuFanTach.Raw ?? 0);
        var maxDuty = baseline.Duty;
        var maxTach = baseline.Tach;
        try
        {
            var factory = EnsureSnapshot(fan);
            var top = factory.Speeds[^1];
            ApplyCurveUnchecked(fan, Enumerable.Repeat(top, factory.Speeds.Count).ToArray());
            var end = _services.Clock.Now + TimeSpan.FromSeconds(30);
            while (_services.Clock.Now < end)
            {
                _services.Clock.Sleep(TimeSpan.FromSeconds(2));
                maxDuty = Math.Max(maxDuty, TryRead("cpu.fanSpeed") ?? 0);
                maxTach = Math.Max(maxTach, GetTelemetry().CpuFanTach.Raw ?? 0);
            }
            var rose = maxDuty > baseline.Duty || maxTach > baseline.Tach;
            return (rose, $"duty {baseline.Duty} -> {maxDuty} %, tach {baseline.Tach} -> {maxTach} at all points {top} %");
        }
        catch (Exception e) { return (false, e.Message); }
        finally
        {
            TryRun("restore the factory fan curve", RestoreFactoryFans);
        }
    }

    private (bool, string) CheckC1(CheckEnvironment env)
    {
        var original = GetWebcam();
        if (original is not bool on) return (false, "no switchable webcam reported");
        var before = env.Cameras.PresentCameraCount();
        try
        {
            SetWebcamUnchecked(!on);
            _services.Clock.Sleep(TimeSpan.FromSeconds(3));
            var flipped = env.Cameras.PresentCameraCount();
            SetWebcamUnchecked(on);
            _services.Clock.Sleep(TimeSpan.FromSeconds(3));
            var back = env.Cameras.PresentCameraCount();
            var effect = flipped != before && back == before;
            var meaning = on ? "bit 1 = on, as expected" : "bit 1 was clear while the camera was present";
            return (effect, $"cameras {before} -> {flipped} -> {back}{(effect ? $"; {meaning}" : "")}");
        }
        catch (Exception e) { return (false, e.Message); }
        finally
        {
            if (GetWebcam() != original) TryRun("restore the webcam", () => SetWebcamUnchecked(on));
        }
    }

    private (bool, string) CheckB2(CheckEnvironment env)
    {
        var start = env.Battery.Read();
        if (!start.AcOnline || start.Percent <= 50) return (false, $"needs AC power and more than 50 % (now {(start.AcOnline ? "AC" : "battery")}, {start.Percent} %)");
        var stored = ReadForcedDischargeByte();
        if (ForcedDischargeBitSet(stored)) return (false, "the flag is already set; run B1 first");
        var discharging = false;
        var backOnAc = false;
        try
        {
            WriteForcedDischarge(stored, on: true);
            discharging = WaitFor(env, s => !s.AcOnline && s.RateMw < 0, TimeSpan.FromSeconds(15));
            _services.Clock.Sleep(TimeSpan.FromSeconds(15));
        }
        catch (Exception e) { return (false, e.Message); }
        finally
        {
            try
            {
                WriteForcedDischarge(stored, on: false);
                backOnAc = WaitFor(env, s => s.AcOnline, TimeSpan.FromSeconds(15));
            }
            catch (Exception e) { Write($"Clearing the forced-discharge flag failed: {e.Message}"); }
        }
        return (discharging && backOnAc, $"discharging on AC: {(discharging ? "yes" : "no")}; back on AC after clear: {(backOnAc ? "yes" : "no")}");
    }

    internal bool WaitFor(CheckEnvironment env, Func<BatterySample, bool> condition, TimeSpan timeout)
        => WaitFor(env.Battery, condition, timeout);

    internal bool WaitFor(IBatteryMonitor battery, Func<BatterySample, bool> condition, TimeSpan timeout)
    {
        var end = _services.Clock.Now + timeout;
        while (true)
        {
            if (condition(battery.Read())) return true;
            if (_services.Clock.Now >= end) return false;
            _services.Clock.Sleep(TimeSpan.FromSeconds(1));
        }
    }
}
