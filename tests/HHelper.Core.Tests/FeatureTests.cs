using HHelper.Core.Broker;

namespace HHelper.Core.Tests;

public class FeatureGateTests
{
    [Fact]
    public void StartRunsReadOnlyChecksWithoutWriting()
    {
        var r = Shibela.Create(start: true);
        Assert.True(r.Broker.CheckPassed(CheckIds.P1));
        Assert.True(r.Broker.CheckPassed(CheckIds.F1));
        Assert.Empty(r.Transport.Sets);
        Assert.Equal(Shibela.Ec, r.Broker.EcFirmware);
    }

    [Fact]
    public void P1FailsOnUnknownByteAndDisablesPerformanceModeForTheSession()
    {
        var r = Shibela.Create();
        r.Transport.Values[(SafetyRules.MsiSystem, 7)] = 0xC3;
        r.Broker.Start();
        Assert.False(r.Broker.CheckPassed(CheckIds.P1));
        r.Pass(CheckIds.P1, CheckIds.P2);
        Assert.False(r.Broker.Status(Feature.PerformanceMode).Available);
        Assert.Contains("unknown", r.Broker.Status(Feature.PerformanceMode).Reason);
    }

    [Fact]
    public void F1FailsWhenCustomBitIsAlreadySet()
    {
        var r = Shibela.Create();
        r.Transport.Values[(SafetyRules.MsiSystem, 9)] = 0x8D;
        r.Broker.Start();
        Assert.False(r.Broker.CheckPassed(CheckIds.F1));
    }

    [Fact]
    public void ChecksFromAnotherFirmwareDoNotCount()
    {
        var r = Shibela.Create(start: true);
        r.Checks.Save(new CheckResult(CheckIds.P2, true, "old", "158LEMS1.105", r.Clock.Now));
        Assert.False(r.Broker.CheckPassed(CheckIds.P2));
        Assert.Contains("P2", r.Broker.Status(Feature.PerformanceMode).Reason);
    }

    [Fact]
    public void PerformanceModeNeedsP2ButNotTheExperimentalSwitch()
    {
        var r = Shibela.Create(experimental: false, start: true);
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetPerformanceMode("turbo"));
        Assert.Empty(r.Transport.Sets);
        r.Pass(CheckIds.P2);
        r.Broker.SetPerformanceMode("turbo");
        Assert.Equal(0xC4, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Equal("turbo", r.Broker.GetPerformanceMode().Name);
    }

    [Fact]
    public void MsiCenterRunningBlocksControlFeatures()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Pass(CheckIds.P2, CheckIds.F2, CheckIds.F3);
        r.Processes.RunningNames.Add("MSI.CentralServer");
        foreach (var f in new[] { Feature.PerformanceMode, Feature.FanModeAuto, Feature.FanModeSilent, Feature.FanCurve })
        {
            var s = r.Broker.Status(f);
            Assert.False(s.Available);
            Assert.Contains("MSI Center", s.Reason);
        }
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetPerformanceMode("quiet"));
        Assert.Empty(r.Transport.Sets);
    }

    [Fact]
    public void FanFeaturesNeedTheExperimentalSwitchForThisBoard()
    {
        var r = Shibela.Create(experimental: false, start: true);
        r.Pass(CheckIds.F2, CheckIds.F3);
        Assert.Contains("Experimental", r.Broker.Status(Feature.FanCurve).Reason);
        r.Settings.ExperimentalControlsForBoard = "MS-17L1";
        Assert.False(r.Broker.Status(Feature.FanModeSilent).Available);
        r.Settings.ExperimentalControlsForBoard = Shibela.Board;
        Assert.True(r.Broker.Status(Feature.FanModeSilent).Available);
    }

    [Fact]
    public void NonReadOnlyChecksNeedTheExperimentalSwitch()
    {
        var r = Shibela.Create(experimental: false, start: true);
        Assert.Throws<WriteRefusedException>(() => r.Broker.RunCheck(CheckIds.F2, r.Env));
        Assert.Empty(r.Transport.Sets);
    }
}

public class PerformanceModeTests
{
    private static Rig Ready()
    {
        var r = Shibela.Create(start: true);
        r.Pass(CheckIds.P2);
        return r;
    }

    [Fact]
    public void RefusesUnknownModesAndValuesOutsideTheCeiling()
    {
        var r = Ready();
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetPerformanceMode("extreme"));
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetPerformanceRawUnchecked(0xC3));
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetPerformanceRawUnchecked(0xC5));
        Assert.Empty(r.Transport.Sets);
    }

    [Fact]
    public void RetriesThreeTimesThenRestoresPreviousValue()
    {
        var r = Ready();
        r.Transport.OnSetStores = (g, i, v) => g == SafetyRules.MsiSystem && i == 7 && v == 0xC4 ? 0xC0 : v;
        Assert.Throws<WriteVerifyFailedException>(() => r.Broker.SetPerformanceMode("turbo"));
        var sets = r.Transport.Sets.Where(s => s.Instance == 7).Select(s => s.Value).ToList();
        Assert.Equal(new[] { 0xC4, 0xC4, 0xC4, 0xC0 }, sets);
        Assert.Equal(0xC0, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
    }

    [Fact]
    public void SecondAttemptCanSucceed()
    {
        var r = Ready();
        var first = true;
        r.Transport.OnSetStores = (g, i, v) => { if (i == 7 && first) { first = false; return 0xC0; } return v; };
        r.Broker.SetPerformanceMode("quiet");
        Assert.Equal(0xC1, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
    }
}

public class FanModeTests
{
    private static Rig Ready()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Pass(CheckIds.F2, CheckIds.F3);
        return r;
    }

    [Fact]
    public void SilentAndAutoOnlyTouchFanModeBits()
    {
        var r = Ready();
        r.Broker.SetFanMode(FanMode.Silent);
        Assert.Equal(0x1D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Equal(FanMode.Silent, r.Broker.GetFanMode().Mode);
        r.Broker.SetFanMode(FanMode.Auto);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
    }

    [Fact]
    public void AutoClearsBit6()
    {
        var r = Ready();
        r.Transport.Values[(SafetyRules.MsiSystem, 9)] = 0x4D;
        r.Broker.SetFanMode(FanMode.Auto);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
    }

    [Fact]
    public void OtherBitsMovingRestoresTheWholeByte()
    {
        var r = Ready();
        r.Transport.OnSetStores = (g, i, v) => g == SafetyRules.MsiSystem && i == 9 && v == 0x1D ? 0x1C : v;
        Assert.Throws<WriteVerifyFailedException>(() => r.Broker.SetFanMode(FanMode.Silent));
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
    }

    [Fact]
    public void BitWritesOutsideTheMaskAreRefused()
    {
        var r = Ready();
        var entry = r.Broker.One("fan.mode");
        Assert.Throws<WriteRefusedException>(() => r.Broker.WriteBits(entry, 0x01, 0));
        Assert.Throws<WriteRefusedException>(() => r.Broker.WriteValue(entry, 0x80));
        Assert.Empty(r.Transport.Sets);
    }
}

public class FanCurveTests
{
    private static Rig Ready(bool experimental = true)
    {
        var r = Shibela.Create(experimental: experimental, start: true);
        r.Pass(CheckIds.F2, CheckIds.F3);
        return r;
    }

    [Fact]
    public void CurveReadIncludesTheSeventhPoint()
    {
        var r = Ready();
        var c = r.Broker.GetFanCurve("cpu");
        Assert.Equal(Shibela.CpuThresholds, c.Thresholds);
        Assert.Equal(Shibela.CpuSpeeds, c.Speeds);
        Assert.Equal(Shibela.CpuSpeedLast, c.SpeedLast);
    }

    [Fact]
    public void ApplySnapshotsWritesOnlySpeedsThenSetsCustom()
    {
        var r = Ready();
        byte[] speeds = [40, 45, 50, 60, 70, 80];
        r.Broker.SetFanCurve("cpu", speeds);

        Assert.Equal(Shibela.CpuSpeeds, r.Snapshots.Items["cpu"].Factory.Speeds);
        var sets = r.Transport.Sets;
        Assert.Equal(7, sets.Count);
        Assert.All(sets.Take(6), s => { Assert.Equal(SafetyRules.MsiCpu, s.Guid); Assert.InRange(s.Instance, 11, 16); });
        Assert.Equal((SafetyRules.MsiSystem, 9), (sets[6].Guid, sets[6].Instance));
        Assert.Equal(0x8D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Equal(FanMode.Custom, r.Broker.GetFanMode().Mode);
        Assert.DoesNotContain(sets, s => s.Guid == SafetyRules.MsiCpu && (s.Instance == 17 || s.Instance is >= 5 and <= 10));
    }

    [Fact]
    public void InvalidCurveIsRefusedBeforeAnyWrite()
    {
        var r = Ready();
        var ex = Assert.Throws<WriteRefusedException>(() => r.Broker.SetFanCurve("cpu", [38, 43, 48, 54, 60, 65]));
        Assert.Contains("last point", ex.Message);
        Assert.Empty(r.Transport.Sets);
    }

    [Fact]
    public void RefusedWithoutExperimentalSwitch()
    {
        var r = Ready(experimental: false);
        Assert.Throws<WriteRefusedException>(() => r.Broker.SetFanCurve("cpu", Shibela.CpuSpeeds));
        Assert.Empty(r.Transport.Sets);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void VerifyFailureRestoresFactoryAndAuto()
    {
        var r = Ready();
        var fail = true;
        r.Transport.OnSetStores = (g, i, v) => fail && g == SafetyRules.MsiVga && i == 13 && v == 55 ? 0 : v;
        Assert.Throws<WriteVerifyFailedException>(() => r.Broker.SetFanCurve("gpu", [10, 45, 55, 60, 70, 80]));
        fail = false;
        Assert.Equal(new byte[] { 0, 43, 48, 54, 60, 70 }, r.Broker.GetFanCurve("gpu").Speeds);
        Assert.Equal(FanMode.Auto, r.Broker.GetFanMode().Mode);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void ReturnToAutoRestoresFactorySpeeds()
    {
        var r = Ready();
        r.Broker.SetFanCurve("cpu", [40, 45, 50, 60, 70, 80]);
        r.Broker.SetFanMode(FanMode.Auto);
        Assert.Equal(Shibela.CpuSpeeds, r.Broker.GetFanCurve("cpu").Speeds);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void ExitRestoresUnlessKeepCurve()
    {
        var r = Ready();
        r.Broker.SetFanCurve("cpu", [40, 45, 50, 60, 70, 80]);
        r.Broker.OnExit();
        Assert.Equal(Shibela.CpuSpeeds, r.Broker.GetFanCurve("cpu").Speeds);

        var k = Ready();
        k.Settings.KeepFanCurveOnExit = true;
        k.Broker.SetFanCurve("cpu", [40, 45, 50, 60, 70, 80]);
        k.Broker.OnExit();
        Assert.Equal(40, k.Transport.Values[(SafetyRules.MsiCpu, 11)]);
        Assert.Single(k.Snapshots.Items);
    }

    [Fact]
    public void StartRestoresLeftoverSnapshot()
    {
        var r = Shibela.Create();
        r.Snapshots.Save(new FanSnapshot("msi-ms-158l", Shibela.Board, "cpu",
            new FanCurve(Shibela.CpuThresholds, Shibela.CpuSpeeds, Shibela.CpuSpeedLast), r.Clock.Now));
        r.Transport.Values[(SafetyRules.MsiCpu, 12)] = 60;
        r.Transport.Values[(SafetyRules.MsiSystem, 9)] = 0x8D;
        r.Broker.Start();
        Assert.Equal(43, r.Transport.Values[(SafetyRules.MsiCpu, 12)]);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void SnapshotFromAnotherBoardIsNeverWritten()
    {
        var r = Shibela.Create();
        r.Snapshots.Save(new FanSnapshot("msi-ms-158l", "MS-17L1", "cpu",
            new FanCurve([1, 2, 3, 4, 5, 6], [1, 2, 3, 4, 5, 6]), r.Clock.Now));
        r.Broker.Start();
        Assert.DoesNotContain(r.Transport.Sets, s => s.Guid == SafetyRules.MsiCpu);
    }

    [Fact]
    public void WriteBufferMatchesQueryShape()
    {
        var r = Ready();
        r.Transport.QueryLength = 1;
        r.Broker.SetFanCurve("cpu", [40, 45, 50, 60, 70, 85]);
        Assert.Equal(40, r.Transport.Values[(SafetyRules.MsiCpu, 11)]);
    }
}

public class WebcamTests
{
    [Fact]
    public void TogglesOnlyBit1()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Pass(CheckIds.C1);
        Assert.True(r.Broker.GetWebcam());
        r.Broker.SetWebcam(false);
        Assert.Equal(0x09, r.Transport.Values[(SafetyRules.MsiDevice, 0)]);
        Assert.False(r.Broker.GetWebcam());
        r.Broker.SetWebcam(true);
        Assert.Equal(0x0B, r.Transport.Values[(SafetyRules.MsiDevice, 0)]);
    }

    [Fact]
    public void UnsupportedWhenCapsBitClear()
    {
        var r = Shibela.Create(experimental: true);
        r.Transport.Values[(SafetyRules.MsiDevice, 1)] = 0;
        r.Broker.Start();
        r.Pass(CheckIds.C1);
        Assert.Null(r.Broker.GetWebcam());
        Assert.False(r.Broker.Status(Feature.Webcam).Available);
    }

    [Fact]
    public void OtherBitsChangingRestoresByteAndDisablesForSession()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Pass(CheckIds.C1);
        r.Transport.OnSetStores = (g, i, v) => g == SafetyRules.MsiDevice && v == 0x09 ? 0x49 : v;
        Assert.Throws<WriteVerifyFailedException>(() => r.Broker.SetWebcam(false));
        Assert.Equal(0x0B, r.Transport.Values[(SafetyRules.MsiDevice, 0)]);
        Assert.False(r.Broker.Status(Feature.Webcam).Available);
    }

    [Fact]
    public void WebcamIsNotBlockedByMsiCenter()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Pass(CheckIds.C1);
        r.Processes.RunningNames.Add("MSIAPService");
        Assert.True(r.Broker.Status(Feature.Webcam).Available);
    }
}

public class CheckTests
{
    [Fact]
    public void B1ClearsALeftoverFlagKeepingOtherBits()
    {
        var r = Shibela.Create(start: true);
        r.Transport.Values[(SafetyRules.MsiAp, 0)] = 0x81;
        var result = r.Broker.RunCheck(CheckIds.B1);
        Assert.True(result.Passed);
        Assert.Equal(0x80, r.Transport.Values[(SafetyRules.MsiAp, 0)]);
    }

    [Fact]
    public void B1PassesWithoutWritingWhenClear()
    {
        var r = Shibela.Create(start: true);
        Assert.True(r.Broker.RunCheck(CheckIds.B1).Passed);
        Assert.Empty(r.Transport.Sets);
    }

    [Fact]
    public void P2PassesWhenTurboRunsHotterAndRestoresMode()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Transport.QueryOverride = (g, i) => g == SafetyRules.MsiCpu && i == 2
            ? (r.Transport.Values[(SafetyRules.MsiSystem, 7)] == 0xC4 ? 80 : 40)
            : null;
        var result = r.Broker.RunCheck(CheckIds.P2, r.Env);
        Assert.True(result.Passed, result.Detail);
        Assert.Equal(0xC0, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
        Assert.Null(r.Load.Running);
    }

    [Fact]
    public void P2FailsWithoutEffect()
    {
        var r = Shibela.Create(experimental: true, start: true);
        var result = r.Broker.RunCheck(CheckIds.P2, r.Env);
        Assert.False(result.Passed);
        Assert.Contains("no difference", result.Detail);
        Assert.Equal(0xC0, r.Transport.Values[(SafetyRules.MsiSystem, 7)]);
    }

    [Fact]
    public void F2PassesAndRestoresTheFanModeByte()
    {
        var r = Shibela.Create(experimental: true, start: true);
        var result = r.Broker.RunCheck(CheckIds.F2, r.Env);
        Assert.True(result.Passed, result.Detail);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
    }

    [Fact]
    public void F3PassesWhenFanSpeedsUpAndRestoresFactory()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Transport.QueryOverride = (g, i) => g == SafetyRules.MsiCpu && i == 2
            ? ((r.Transport.Values[(SafetyRules.MsiSystem, 9)] & 0x80) != 0 ? 70 : 38)
            : null;
        var result = r.Broker.RunCheck(CheckIds.F3, r.Env);
        Assert.True(result.Passed, result.Detail);
        Assert.Equal(Shibela.CpuSpeeds, r.Broker.GetFanCurve("cpu").Speeds);
        Assert.Equal(0x0D, r.Transport.Values[(SafetyRules.MsiSystem, 9)]);
        Assert.Empty(r.Snapshots.Items);
    }

    [Fact]
    public void C1PassesWhenTheCameraDisappearsAndComesBack()
    {
        var r = Shibela.Create(experimental: true, start: true);
        var result = r.Broker.RunCheck(CheckIds.C1, r.Env);
        Assert.True(result.Passed, result.Detail);
        Assert.Equal(0x0B, r.Transport.Values[(SafetyRules.MsiDevice, 0)]);
    }

    [Fact]
    public void B2PassesWhenWindowsSeesBatteryPowerAndClearsTheFlag()
    {
        var r = Shibela.Create(experimental: true, start: true);
        var result = r.Broker.RunCheck(CheckIds.B2, r.Env);
        Assert.True(result.Passed, result.Detail);
        Assert.Equal(0x80, r.Transport.Values[(SafetyRules.MsiAp, 0)]);
    }

    [Fact]
    public void B2FailsAndStillClearsWhenTheEcIgnoresTheFlag()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Battery.ForcedDischargeWorks = false;
        var result = r.Broker.RunCheck(CheckIds.B2, r.Env);
        Assert.False(result.Passed);
        Assert.Equal(0x80, r.Transport.Values[(SafetyRules.MsiAp, 0)]);
    }

    [Fact]
    public void B2NeedsAcAndMoreThanHalfCharge()
    {
        var r = Shibela.Create(experimental: true, start: true);
        r.Battery.Percent = 40;
        Assert.False(r.Broker.RunCheck(CheckIds.B2, r.Env).Passed);
        Assert.Empty(r.Transport.Sets);
    }

    [Fact]
    public void ForcedDischargeWritesNeverTouchOtherBits()
    {
        var r = Shibela.Create(start: true);
        var entry = r.Broker.One("battery.forceDischarge");
        Assert.Throws<WriteRefusedException>(() => r.Broker.WriteFromStored(entry, 0x80, 0x81 | 0x02));
        Assert.Throws<WriteRefusedException>(() => r.Broker.WriteValue(entry, 0x81));
        Assert.Empty(r.Transport.Sets);
    }
}
