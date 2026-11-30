using HHelper.Core.Broker;
using HHelper.Core.Profiles;

namespace HHelper.Core.Tests;

public class BrokerTests
{
    private static void AssertOnlyAllowlisted(FakeTransport t, CompiledProfile p)
    {
        foreach (var (guid, instance) in t.Touched)
        {
            Assert.False(SafetyRules.IsForbiddenInstance(guid, instance), $"touched forbidden {guid} {instance}");
            Assert.NotNull(p.Find(guid, instance));
        }
    }

    [Fact]
    public void ModelGateRefusesOtherBoardsWithoutTouchingHardware()
    {
        var r = Shibela.Create(board: "MS-17L1"); var broker = r.Broker; var t = r.Transport;
        Assert.Throws<InvalidOperationException>(broker.Start);
        Assert.Empty(t.Log);
    }

    [Fact]
    public void ReadRequestsOnlyTouchAllowlistedInstances()
    {
        var r = Shibela.Create(); var broker = r.Broker; var t = r.Transport;
        broker.Start();
        broker.GetTelemetry();
        broker.GetDiagnostics();
        broker.GetBatteryExtras();
        foreach (var fan in broker.Fans) broker.GetFanCurve(fan);
        AssertOnlyAllowlisted(t, broker.Profile);
        Assert.DoesNotContain(t.Log, l => l.Op == "set");
    }

    [Fact]
    public void TelemetryDecodesValues()
    {
        var r = Shibela.Create(); var broker = r.Broker; var t = r.Transport;
        t.Values[(SafetyRules.MsiCpu, 1)] = 61;
        t.Values[(SafetyRules.MsiVga, 1)] = 48;
        t.Values[(SafetyRules.MsiCpu, 2)] = 35;
        t.Values[(SafetyRules.MsiAp, 7)] = 0x0B;
        t.Values[(SafetyRules.MsiAp, 6)] = 0x54;
        t.Values[(SafetyRules.MsiPower, 0)] = 0b101;
        broker.Start();
        var tel = broker.GetTelemetry();
        Assert.Equal(61, tel.CpuTemperatureC);
        Assert.Equal(48, tel.GpuTemperatureC);
        Assert.Equal(35, tel.CpuFanDuty);
        Assert.Equal(0x0B54, tel.CpuFanTach.Raw);
        Assert.False(tel.CpuFanTach.Unstable);
        Assert.True(tel.OnAc);
    }

    [Fact]
    public void TachReportsUnstableWhenReadsNeverAgree()
    {
        var r = Shibela.Create(); var broker = r.Broker; var t = r.Transport;
        var counter = 0;
        t.QueryOverride = (g, i) => g == SafetyRules.MsiAp && i == 6 ? counter++ : null;
        broker.Start();
        var tel = broker.GetTelemetry();
        Assert.True(tel.CpuFanTach.Unstable);
        Assert.Null(tel.CpuFanTach.Raw);
    }

    [Fact]
    public void TachRetriesUntilTwoReadsMatch()
    {
        var r = Shibela.Create(); var broker = r.Broker; var t = r.Transport;
        var reads = 0;
        // First pair tears (low byte changes between reads), second attempt is stable.
        t.QueryOverride = (g, i) => g == SafetyRules.MsiAp && i == 4 ? (++reads <= 1 ? 0x10 : 0x20) : null;
        broker.Start();
        Assert.Equal(0x20, broker.GetTelemetry().GpuFanTach.Raw);
    }

    [Fact]
    public void EcInfoIsReadOnceAtStart()
    {
        var r = Shibela.Create(); var broker = r.Broker; var t = r.Transport;
        var text = "158LEMS1.105";
        for (var i = 6; i < 34; i++) t.Values.Remove((SafetyRules.MsiSoftware, i));
        for (var i = 0; i < text.Length; i++) t.Values[(SafetyRules.MsiSoftware, 6 + i)] = text[i];
        broker.Start();
        Assert.Equal(text, broker.GetDiagnostics().EcFirmware);
        var ecReads = t.Log.Count(l => l.Guid == SafetyRules.MsiSoftware);
        broker.GetDiagnostics();
        Assert.Equal(ecReads, t.Log.Count(l => l.Guid == SafetyRules.MsiSoftware));
    }

    [Fact]
    public void EcInfoFallsBackToHex()
    {
        Assert.Equal("ABC", MsiBroker.DecodeEcInfo("ABC\0\0"u8));
        Assert.Equal("4101FF", MsiBroker.DecodeEcInfo(new byte[] { 0x41, 0x01, 0xFF }));
    }

    [Fact]
    public void GraphicsVariableDecodes()
    {
        var def = Shibela.Profile().Source.Graphics;
        var data = new byte[8];
        data[4] = 4; data[6] = 1;
        Assert.Equal("hybrid, primary integrated", MsiBroker.DecodeGraphics(data, def));
        data[4] = 0; data[6] = 2;
        Assert.Equal("disabled, primary external", MsiBroker.DecodeGraphics(data, def));
        Assert.StartsWith("unknown", MsiBroker.DecodeGraphics(null, def));
    }

    [Fact]
    public void EventsDecodeCodeAndArgument()
    {
        var r = Shibela.Create(); var broker = r.Broker; var events = r.Events;
        var seen = new List<MsiEvent>();
        broker.EventReceived += seen.Add;
        broker.Start();
        Assert.Equal(new Guid("5B3CC38A-40D9-7245-8AE6-1145B751BE3F"), events.Guid);
        events.Handler!([0x62, 0x05, 0x00, 0x00]);
        events.Handler!([0x99, 0x00, 0x00, 0x00]);
        Assert.Equal(0x62, seen[0].Code);
        Assert.Equal(0x05, seen[0].Argument);
        Assert.Equal("brightness", seen[0].Group);
        Assert.Null(seen[1].Group);
    }

}
