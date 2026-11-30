using HHelper.Core.Profiles;

namespace HHelper.Core.Broker;

/// <summary>Phase W features (spec part 2, section 2): performance mode, fan mode, fan curve speeds, webcam.</summary>
public sealed partial class MsiBroker
{
    private bool _perfUnknownThisSession;
    private bool _webcamDisabledThisSession;

    // ---- Gates --------------------------------------------------------------------------

    /// <summary>Whether a feature can be written now, and if not, why (part 2 sections 6, 8 and 9).</summary>
    public FeatureStatus Status(Feature feature)
    {
        var p = _profile.Source;
        switch (feature)
        {
            case Feature.PerformanceMode:
                if (p.Performance is null) return FeatureStatus.No("Not available on this model.");
                if (_perfUnknownThisSession) return FeatureStatus.No("The performance mode reads as an unknown value; writes are off until H-Helper restarts.");
                if (Blocked(CheckIds.P1, CheckIds.P2) is { } c) return c;
                return ControlConflict() ?? FeatureStatus.Ok; // part 2 section 9: no experimental switch once P1 and P2 pass
            case Feature.FanModeAuto:
                if (p.FanMode is null) return FeatureStatus.No("Not available on this model.");
                return Blocked(CheckIds.F1) ?? ControlConflict() ?? Experimental() ?? FeatureStatus.Ok;
            case Feature.FanModeSilent:
                if (p.FanMode is null) return FeatureStatus.No("Not available on this model.");
                return Blocked(CheckIds.F1, CheckIds.F2) ?? ControlConflict() ?? Experimental() ?? FeatureStatus.Ok;
            case Feature.FanCurve:
                if (p.FanMode is null || p.FanCurves is null) return FeatureStatus.No("Not available on this model.");
                return Blocked(CheckIds.F1, CheckIds.F3) ?? ControlConflict() ?? Experimental() ?? FeatureStatus.Ok;
            case Feature.Webcam:
                if (p.Webcam is null || WebcamSupported() != true) return FeatureStatus.No("This laptop does not report a switchable webcam.");
                if (_webcamDisabledThisSession) return FeatureStatus.No("A webcam write changed other bits; the feature is off until H-Helper restarts.");
                return Blocked(CheckIds.C1) ?? Experimental() ?? FeatureStatus.Ok;
            case Feature.Calibration:
                if (p.ForcedDischarge is null) return FeatureStatus.No("Not available on this model.");
                return Blocked(CheckIds.B1, CheckIds.B2) ?? ControlConflict() ?? Experimental() ?? FeatureStatus.Ok;
            default:
                return FeatureStatus.No("Unknown feature.");
        }
    }

    internal void Require(Feature feature)
    {
        var s = Status(feature);
        if (!s.Available) throw new WriteRefusedException(s.Reason!);
    }

    /// <summary>Names of running MSI processes that re-apply performance, fan and battery settings (part 2, section 8).</summary>
    public IReadOnlyList<string> ConflictingControlProcesses()
        => _profile.Source.Coexistence is { } c ? _services.Processes.Running(c.Control) : [];

    private FeatureStatus? ControlConflict()
        => ConflictingControlProcesses() is { Count: > 0 } running
            ? FeatureStatus.No($"MSI Center is running ({string.Join(", ", running)}) and would fight over this setting. Close MSI Center to use it.")
            : null;

    private FeatureStatus? Experimental()
        => ExperimentalEnabled ? null : FeatureStatus.No("Experimental controls are off. Turn them on in Settings by typing this laptop's board ID.");

    private FeatureStatus? Blocked(params string[] checks)
    {
        var missing = checks.Where(c => !CheckPassed(c)).ToList();
        return missing.Count == 0 ? null : FeatureStatus.No($"Needs check {string.Join(" and ", missing)} to pass first (Checks tab).");
    }

    public bool CheckPassed(string id)
        => _services.Checks.Load().TryGetValue(id, out var r) && r.Passed && r.EcFirmware == _ecFirmware;

    public IReadOnlyDictionary<string, CheckResult> CheckResults() => _services.Checks.Load();

    internal void RecordCheck(string id, bool passed, string detail)
    {
        _services.Checks.Save(new CheckResult(id, passed, detail, _ecFirmware, _services.Clock.Now));
        Write($"Check {id} {(passed ? "passed" : "failed")}: {detail}");
    }

    // ---- Performance mode (2.1) ---------------------------------------------------------

    public IReadOnlyList<string> PerformanceModes => _profile.Source.Performance?.Modes.Keys.ToList() ?? [];

    public PerformanceReading GetPerformanceMode()
    {
        if (_profile.Source.Performance is not { } perf) return new PerformanceReading(null, null);
        var raw = TryRead(perf.Feature) is int v ? (byte)v : (byte?)null;
        return new PerformanceReading(raw, raw is byte b ? NameOf(perf, b) : null);
    }

    private static string? NameOf(PerformanceDefinition perf, byte value)
    {
        // Bits 7 and 6 set, bits 5..3 clear, mode 0..4 (P1); then it must be one of the profile's modes.
        if ((value & 0xC0) != 0xC0 || (value & 0x38) != 0 || (value & 0x07) > 4) return null;
        return perf.Modes.FirstOrDefault(m => ProfileLoader.ParseByte(m.Value) == value).Key;
    }

    public void SetPerformanceMode(string mode)
    {
        Require(Feature.PerformanceMode);
        SetPerformanceModeUnchecked(mode);
    }

    /// <summary>Write with up to 3 attempts 500 ms apart; on failure the previous value is restored.</summary>
    internal void SetPerformanceModeUnchecked(string mode)
    {
        var perf = _profile.Source.Performance ?? throw new WriteRefusedException("Not available on this model.");
        if (!perf.Modes.TryGetValue(mode, out var text)) throw new WriteRefusedException($"Unknown performance mode '{mode}'.");
        var value = ProfileLoader.ParseByte(text);
        var entry = One(perf.Feature);
        var previous = (byte)ReadInstance(entry);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                WriteValue(entry, value);
                Write($"Performance mode set to {mode} (0x{value:X2}).");
                return;
            }
            catch (WriteVerifyFailedException) when (attempt < 3)
            {
                _services.Clock.Sleep(TimeSpan.FromMilliseconds(500));
            }
            catch (WriteVerifyFailedException e)
            {
                if (NameOf(perf, previous) is not null)
                    try { WriteValue(entry, previous); } catch (Exception) { /* reported below */ }
                throw new WriteVerifyFailedException($"Performance mode did not stick after 3 attempts: {e.Message}");
            }
        }
    }

    internal void SetPerformanceRawUnchecked(byte value)
    {
        var perf = _profile.Source.Performance ?? throw new WriteRefusedException("Not available on this model.");
        var name = NameOf(perf, value) ?? throw new WriteRefusedException($"0x{value:X2} is not a known performance mode.");
        SetPerformanceModeUnchecked(name);
    }

    // ---- Fan mode (2.2) -----------------------------------------------------------------

    public FanModeReading GetFanMode()
    {
        if (_profile.Source.FanMode is not { } fm) return new FanModeReading(null, null);
        if (TryRead(fm.Feature) is not int v) return new FanModeReading(null, null);
        var raw = (byte)v;
        FanMode mode = (raw & (1 << fm.AdvancedBit)) != 0 ? FanMode.Custom
            : (raw & (1 << fm.SilentBit)) != 0 ? FanMode.Silent
            : FanMode.Auto;
        return new FanModeReading(raw, mode);
    }

    /// <summary>Auto or Silent. Leaving a custom curve switches to Auto and writes the factory speeds back first.</summary>
    public void SetFanMode(FanMode mode)
    {
        switch (mode)
        {
            case FanMode.Auto: Require(Feature.FanModeAuto); break;
            case FanMode.Silent: Require(Feature.FanModeSilent); break;
            default: throw new WriteRefusedException("Use SetFanCurve to switch to a custom curve.");
        }
        if (GetFanMode().Mode == FanMode.Custom || Fans.Any(HasFanSnapshot))
            RestoreFactoryFans();
        SetFanModeBits(mode);
    }

    internal void SetFanModeBits(FanMode mode)
    {
        var fm = _profile.Source.FanMode ?? throw new WriteRefusedException("Not available on this model.");
        byte adv = (byte)(1 << fm.AdvancedBit), clr = (byte)(1 << fm.AutoClearBit), sil = (byte)(1 << fm.SilentBit);
        var (set, clear) = mode switch
        {
            FanMode.Auto => ((byte)0, (byte)(adv | clr | sil)),
            FanMode.Silent => (sil, (byte)(adv | clr)),
            FanMode.Custom => (adv, sil),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        var (before, after) = WriteBits(One(fm.Feature), set, clear);
        Write($"Fan mode {mode}: 0x{before:X2} -> 0x{after:X2}.");
    }

    /// <summary>Restores a stored fan-mode byte, changing only the fan-mode bits.</summary>
    internal void RestoreFanModeByte(byte stored)
    {
        var fm = _profile.Source.FanMode ?? throw new WriteRefusedException("Not available on this model.");
        var mask = (byte)((1 << fm.AdvancedBit) | (1 << fm.AutoClearBit) | (1 << fm.SilentBit));
        WriteBits(One(fm.Feature), (byte)(stored & mask), (byte)(~stored & mask));
    }

    // ---- Fan curve speeds (2.3) ---------------------------------------------------------

    /// <summary>Writes six speed points for one fan, then switches the fan mode to Custom.</summary>
    public void SetFanCurve(string fan, IReadOnlyList<byte> speeds)
    {
        Require(Feature.FanCurve);
        ApplyCurveUnchecked(fan, speeds);
    }

    internal void ApplyCurveUnchecked(string fan, IReadOnlyList<byte> speeds)
    {
        var def = FanDef(fan);
        var factory = EnsureSnapshot(fan);
        var reason = FanCurveValidator.Validate(speeds, factory, _profile.Source.FanCurves!.SpeedMarginBelowFactory);
        if (reason is not null) throw new WriteRefusedException(reason);

        var entries = _profile.Feature(def.Speeds);
        try
        {
            for (var i = 0; i < entries.Count; i++) WriteValue(entries[i], speeds[i]);
            SetFanModeBits(FanMode.Custom);
            Write($"Applied {fan} curve [{string.Join(",", speeds)}].");
        }
        catch (Exception e)
        {
            Write($"Writing the {fan} curve failed ({e.Message}); restoring factory values.");
            TryRun("restore the factory fan curve", RestoreFactoryFans);
            throw;
        }
    }

    /// <summary>Saves the factory table before the first write (part 1 rule 6).</summary>
    internal FanCurve EnsureSnapshot(string fan)
    {
        var snapshot = _services.Snapshots.Load(fan);
        if (snapshot is not null && snapshot.BoardId == BoardId && snapshot.ProfileId == _profile.Id) return snapshot.Factory;
        var factory = GetFanCurve(fan);
        _services.Snapshots.Save(new FanSnapshot(_profile.Id, BoardId, fan, factory, _services.Clock.Now));
        return factory;
    }

    /// <summary>
    /// Leaving custom mode (2.3): fan mode Auto, then the factory speeds of every fan with a snapshot.
    /// Always allowed (it only returns to factory state). Snapshots are deleted once every value verifies.
    /// </summary>
    public void RestoreFactoryFans()
    {
        Exception? first = null;
        if (_profile.Source.FanMode is not null)
            try { SetFanModeBits(FanMode.Auto); } catch (Exception e) { first ??= e; }

        foreach (var fan in Fans)
        {
            var snapshot = _services.Snapshots.Load(fan);
            if (snapshot is null) continue;
            if (!string.Equals(snapshot.BoardId, BoardId, StringComparison.OrdinalIgnoreCase) || snapshot.ProfileId != _profile.Id)
            {
                Write($"Ignoring the {fan} snapshot: it was taken on {snapshot.BoardId}/{snapshot.ProfileId}.");
                continue;
            }
            var entries = _profile.Feature(FanDef(fan).Speeds);
            var ok = true;
            for (var i = 0; i < entries.Count && i < snapshot.Factory.Speeds.Count; i++)
            {
                try { WriteValue(entries[i], snapshot.Factory.Speeds[i]); }
                catch (Exception e) { ok = false; first ??= e; }
            }
            if (ok)
            {
                _services.Snapshots.Delete(fan);
                Write($"Restored factory {fan} speeds [{string.Join(",", snapshot.Factory.Speeds)}].");
            }
        }
        if (first is not null) throw new WriteVerifyFailedException($"Restoring the factory fan state was incomplete: {first.Message}");
    }

    // ---- Webcam (2.4) -------------------------------------------------------------------

    /// <summary>True/false when supported; null when this laptop has no switchable webcam.</summary>
    public bool? GetWebcam()
    {
        if (_profile.Source.Webcam is not { } w || WebcamSupported() != true) return null;
        return TryRead(w.Feature) is int v ? (v & (1 << w.Bit)) != 0 : null;
    }

    private bool? WebcamSupported()
    {
        if (_profile.Source.Webcam is not { } w) return false;
        if (w.SupportedFeature is null) return true;
        return TryRead(w.SupportedFeature) is int caps ? (caps & (1 << w.SupportedBit)) != 0 : null;
    }

    public void SetWebcam(bool on)
    {
        Require(Feature.Webcam);
        SetWebcamUnchecked(on);
    }

    internal void SetWebcamUnchecked(bool on)
    {
        var w = _profile.Source.Webcam ?? throw new WriteRefusedException("Not available on this model.");
        var bit = (byte)(1 << w.Bit);
        try
        {
            WriteBits(One(w.Feature), on ? bit : (byte)0, on ? (byte)0 : bit);
            Write($"Webcam {(on ? "on" : "off")}.");
        }
        catch (WriteVerifyFailedException)
        {
            _webcamDisabledThisSession = true;
            throw;
        }
    }

    // ---- Forced discharge (4.3) ---------------------------------------------------------

    internal byte ReadForcedDischargeByte()
    {
        var fd = _profile.Source.ForcedDischarge ?? throw new WriteRefusedException("Not available on this model.");
        return (byte)ReadInstance(One(fd.Feature));
    }

    internal bool ForcedDischargeBitSet(byte value)
        => (value & (1 << (_profile.Source.ForcedDischarge?.Bit ?? 0))) != 0;

    /// <summary>Writes the stored byte with only the flag bit changed; returns the byte read back afterwards.</summary>
    internal byte WriteForcedDischarge(byte stored, bool on)
    {
        var fd = _profile.Source.ForcedDischarge ?? throw new WriteRefusedException("Not available on this model.");
        var bit = (byte)(1 << fd.Bit);
        var target = on ? (byte)(stored | bit) : (byte)(stored & ~bit);
        var entry = One(fd.Feature);
        WriteFromStored(entry, stored, target);
        var after = (byte)ReadInstance(entry);
        if (((after & bit) != 0) != on)
            throw new WriteVerifyFailedException($"Forced-discharge flag did not {(on ? "set" : "clear")} (read back 0x{after:X2}).");
        return after;
    }
}
