using HHelper.Core.Broker;
using HHelper.Core.Calibration;
using HHelper.Core.Platform;

namespace HHelper.Core.Tests;

public class CalibrationTests
{
    private sealed class Cal
    {
        public required Rig Rig;
        public required CalibrationRunner Runner;
        public required FakePolicy Policy;
        public required FakeKeepAwake Awake;
        public required MemoryCalibrationStore Store;

        public void Tick(TimeSpan advance)
        {
            Rig.Clock.Advance(advance);
            Runner.Tick();
        }
    }

    private static Cal Make(bool passChecks = true, MemoryCalibrationStore? store = null)
    {
        var r = Shibela.Create(experimental: true, start: true);
        if (passChecks) r.Pass(CheckIds.B1, CheckIds.B2, CheckIds.P2, CheckIds.F2, CheckIds.F3);
        var policy = new FakePolicy();
        var awake = new FakeKeepAwake();
        store ??= new MemoryCalibrationStore();
        var runner = new CalibrationRunner(r.Broker, r.Battery, policy, r.Load, awake, store, r.Clock);
        return new Cal { Rig = r, Runner = runner, Policy = policy, Awake = awake, Store = store };
    }

    [Fact]
    public void RefusesWithoutB2()
    {
        var c = Make(passChecks: false);
        Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters()));
        Assert.Null(c.Store.Record);
    }

    [Fact]
    public void RefusesWhenWindowsCriticalActionDoesNothing()
    {
        var c = Make();
        c.Policy.Value = new CriticalBatteryPolicy(5, 0);
        var ex = Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters()));
        Assert.Contains("Do nothing", ex.Message);
    }

    [Fact]
    public void RefusesWhenCriticalLevelIsNotBelowTheFloor()
    {
        var c = Make();
        c.Policy.Value = new CriticalBatteryPolicy(8, 3);
        Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters(FloorPercent: 8)));
    }

    [Fact]
    public void RefusesOnBatteryAndBadParameters()
    {
        var c = Make();
        Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters(FloorPercent: 3)));
        c.Rig.Battery.ChargerPlugged = false;
        Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters()));
    }

    [Fact]
    public void RefusesWhileACustomCurveIsActive()
    {
        var c = Make();
        c.Rig.Broker.SetFanCurve("cpu", [40, 45, 50, 60, 70, 80]);
        Assert.Throws<WriteRefusedException>(() => c.Runner.Start(new CalibrationParameters()));
    }

    [Fact]
    public void FullRunDischargesToTheFloorAndRestoresEverything()
    {
        var c = Make();
        var r = c.Rig;
        c.Runner.Start(new CalibrationParameters(FloorPercent: 10));
        Assert.True(c.Awake.Held);
        Assert.Equal(CalibrationState.Charge, c.Runner.GetStatus().State);

        r.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        Assert.Equal(CalibrationState.Settle, c.Runner.GetStatus().State);
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.Equal(CalibrationState.Discharge, c.Runner.GetStatus().State);

        // Forced discharge on, cooling assist: turbo and every speed at the factory last point.
        Assert.Equal(0x81, r.Transport.Values[(SafetyRules.MsiAp, 0)]);
        Assert.Equal(0xC4, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Equal(FanMode.Custom, r.Broker.GetFanMode().Mode);
        Assert.All(Enumerable.Range(11, 6), i => Assert.Equal(70, r.Transport.Values[(SafetyRules.MsiCpu, i)]));
        Assert.Equal(LoadLevel.Medium, r.Load.Running);
        Assert.NotNull(c.Store.Record);

        // Too hot: the load pauses, and resumes 10 °C below the limit.
        r.Transport.Values[(SafetyRules.MsiCpu, 1)] = 92;
        c.Tick(TimeSpan.FromSeconds(5));
        Assert.True(r.Load.Paused);
        r.Transport.Values[(SafetyRules.MsiCpu, 1)] = 79;
        c.Tick(TimeSpan.FromSeconds(5));
        Assert.False(r.Load.Paused);

        r.Battery.Percent = 50;
        c.Tick(TimeSpan.FromMinutes(1));
        Assert.NotNull(c.Runner.GetStatus().DischargeEstimate);

        r.Battery.Percent = 10;
        c.Tick(TimeSpan.FromMinutes(1));
        Assert.Equal(CalibrationState.Recharge, c.Runner.GetStatus().State);
        Assert.Equal(0x80, r.Transport.Values[(SafetyRules.MsiAp, 0)]);
        Assert.Null(r.Load.Running);
        Assert.Equal(0xC0, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Equal(Shibela.CpuSpeeds, r.Broker.GetFanCurve("cpu").Speeds);

        r.Battery.Percent = 100;
        c.Tick(TimeSpan.FromMinutes(1));
        Assert.Equal(CalibrationState.Done, c.Runner.GetStatus().State);
        Assert.False(c.Awake.Held);
        Assert.Null(c.Store.Record);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void AbortsWhenTheEcDoesNotDischarge()
    {
        var c = Make();
        c.Rig.Battery.ForcedDischargeWorks = false;
        c.Runner.Start(new CalibrationParameters());
        c.Rig.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.Equal(CalibrationState.Aborted, c.Runner.GetStatus().State);
        Assert.Equal(0x80, c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)]);
        Assert.Null(c.Store.Record);
    }

    [Fact]
    public void UnplugDuringDischargeAbortsAndRestores()
    {
        var c = Make();
        c.Runner.Start(new CalibrationParameters());
        c.Rig.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.Equal(CalibrationState.Discharge, c.Runner.GetStatus().State);
        // Unplugging also makes the EC drop the flag.
        c.Rig.Battery.ChargerPlugged = false;
        c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)] = 0x80;
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.Equal(CalibrationState.Aborted, c.Runner.GetStatus().State);
        Assert.Equal(0xC0, c.Rig.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Equal(FanMode.Auto, c.Rig.Broker.GetFanMode().Mode);
    }

    [Fact]
    public void ReassertsAClearedFlagAndGivesUpAfterThreeTimes()
    {
        var c = Make();
        c.Runner.Start(new CalibrationParameters());
        c.Rig.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        c.Tick(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 2; i++)
        {
            c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)] = 0x80;
            c.Tick(TimeSpan.FromSeconds(61));
            Assert.Equal(CalibrationState.Discharge, c.Runner.GetStatus().State);
            Assert.Equal(0x81, c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)]);
        }
        c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)] = 0x80;
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.Equal(CalibrationState.Aborted, c.Runner.GetStatus().State);
    }

    [Fact]
    public void ChargeStallOffersToContinue()
    {
        var c = Make();
        c.Runner.Start(new CalibrationParameters());
        c.Tick(TimeSpan.FromMinutes(21));
        Assert.Equal(CalibrationState.ChargeStalled, c.Runner.GetStatus().State);
        c.Runner.ContinueFromStall();
        Assert.Equal(CalibrationState.Settle, c.Runner.GetStatus().State);
    }

    [Fact]
    public void CancelRestoresAndReleases()
    {
        var c = Make();
        c.Runner.Start(new CalibrationParameters());
        c.Rig.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        c.Tick(TimeSpan.FromSeconds(61));
        c.Runner.Cancel();
        Assert.Equal(CalibrationState.Aborted, c.Runner.GetStatus().State);
        Assert.Equal(0x80, c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)]);
        Assert.Equal(0xC0, c.Rig.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Null(c.Rig.Load.Running);
        Assert.False(c.Awake.Held);
    }

    [Fact]
    public void RecoverRestoresAnInterruptedRun()
    {
        var store = new MemoryCalibrationStore();
        var c = Make(store: store);
        c.Runner.Start(new CalibrationParameters());
        c.Rig.Battery.Percent = 100;
        c.Tick(TimeSpan.FromSeconds(5));
        c.Tick(TimeSpan.FromSeconds(61));
        Assert.NotNull(store.Record);

        // "Crash": a new process with the same firmware state and the record on disk.
        var r2 = Shibela.Create(experimental: true);
        foreach (var kv in c.Rig.Transport.Values) r2.Transport.Values[kv.Key] = kv.Value;
        foreach (var kv in c.Rig.Snapshots.Items) r2.Snapshots.Items[kv.Key] = kv.Value;
        r2.Settings.KeepFanCurveOnExit = true; // so Start itself leaves the fans to Recover
        r2.Broker.Start();
        var runner2 = new CalibrationRunner(r2.Broker, r2.Battery, new FakePolicy(), r2.Load, new FakeKeepAwake(), store, r2.Clock);
        runner2.Recover();

        Assert.Null(store.Record);
        Assert.Equal(0x80, r2.Transport.Values[(SafetyRules.MsiAp, 0)]);
        Assert.Equal(0xC0, r2.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Equal(0x0D, r2.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Equal(Shibela.CpuSpeeds, r2.Broker.GetFanCurve("cpu").Speeds);
        Assert.Equal(CalibrationState.Aborted, runner2.GetStatus().State);
    }

    [Fact]
    public void RecoverWithoutRecordRunsB1()
    {
        var c = Make();
        c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)] = 0x81;
        c.Runner.Recover();
        Assert.Equal(0x80, c.Rig.Transport.Values[(SafetyRules.MsiAp, 0)]);
    }
}
