using HHelper.Core.Broker;
using HHelper.Core.Lighting;

namespace HHelper.Core.Tests;

internal sealed class FakeKeyboard : IHidFeatureDevice, IHidLocator
{
    public readonly List<byte[]> Sent = new();
    public byte[] State;
    public byte[]? LastQuery;
    public bool Missing;
    public bool FailQueries;
    public int Opens;

    public FakeKeyboard()
    {
        State = new byte[64];
        State[0] = 0x02;
        State[1] = 0x33;
        State[2] = 1; State[3] = 1; State[4] = 10; State[5] = 1;
        State[6] = 255; State[7] = 0; State[8] = 0;
        for (var i = 27; i < 64; i++) State[i] = 0x77;
    }

    public IHidFeatureDevice? Open(ushort vendorId, ushort productId, int reportLength)
    {
        Assert.Equal(0x1462, vendorId);
        Assert.Equal(0x1562, productId);
        Assert.Equal(64, reportLength);
        Opens++;
        return Missing ? null : this;
    }

    public void SetFeature(byte[] report)
    {
        Assert.Equal(64, report.Length);
        Sent.Add(report.ToArray());
        if (report[0] == 0x01) LastQuery = report.ToArray();
        else if (report[0] == 0x02) State = report.ToArray();
        else Assert.Fail($"unexpected report {report[0]}");
    }

    public byte[] GetFeature(byte reportId)
    {
        Assert.Equal(0x01, reportId);
        if (FailQueries) throw new IOException("device gone");
        Assert.NotNull(LastQuery);
        if (LastQuery![2] == 0x01)
        {
            var a = new byte[64];
            a[0] = 0x01; a[4] = 0x01; a[5] = 0x0A;
            return a;
        }
        return State.ToArray();
    }

    public void Dispose() { }
}

public class RgbProtocolTests
{
    [Fact]
    public void OnlyAllowlistedQueriesCanBeBuilt()
    {
        var q = RgbProtocol.BuildQuery(0x91, 0x02);
        Assert.Equal(new byte[] { 0x01, 0x91, 0x02, 0xCC }, q.Take(4));
        Assert.All(q.Skip(3), b => Assert.Equal(0xCC, b));
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildQuery(0x5A, 0x00));
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildQuery(0x5B, 0x00));
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildQuery(0x91, 0x03));
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildQuery(0x90, 0x01));
    }

    [Fact]
    public void SetChangesOnlyBytes2To26()
    {
        var state = new FakeKeyboard().State;
        var b = RgbProtocol.BuildSet(state, new LightingSettings(LightingEffect.Breathing, 2, 5, [new Rgb(1, 2, 3)]));
        Assert.Equal(0x02, b[0]);
        Assert.Equal(0x33, b[1]);
        Assert.Equal(new byte[] { 2, 2, 5, 1, 1, 2, 3 }, b.Skip(2).Take(7));
        Assert.Equal(state.Skip(27), b.Skip(27));
    }

    [Theory]
    [InlineData(7, 1, 1, 1)]
    [InlineData(1, 3, 1, 1)]
    [InlineData(1, 1, 11, 1)]
    [InlineData(1, 1, 1, 0)]
    [InlineData(1, 1, 1, 8)]
    public void SetRefusesValuesOutOfRange(int effect, int a, int b, int colours)
    {
        var s = new LightingSettings((LightingEffect)effect, (byte)a, (byte)b, Enumerable.Repeat(new Rgb(1, 1, 1), colours).ToList());
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildSet(new FakeKeyboard().State, s));
    }

    [Fact]
    public void SetRefusesAnInvalidReadBack()
    {
        var bad = new FakeKeyboard().State;
        bad[0] = 0x01;
        Assert.Throws<WriteRefusedException>(() => RgbProtocol.BuildSet(bad, new LightingSettings(LightingEffect.Static, 1, 10, [new Rgb(1, 1, 1)])));
    }

    [Fact]
    public void PresetsFollowTheSpec()
    {
        var off = RgbProtocol.Normalize(new LightingSettings(LightingEffect.Off, 1, 10, [new Rgb(1, 1, 1), new Rgb(2, 2, 2)]));
        Assert.Equal(0, off.Brightness);
        Assert.Single(off.Colours);
        Assert.Equal(7, RgbProtocol.Normalize(new LightingSettings(LightingEffect.ColourCycle, 1, 10, [new Rgb(1, 1, 1)])).Colours.Count);
        Assert.Single(RgbProtocol.Normalize(new LightingSettings(LightingEffect.Breathing, 1, 10, RgbProtocol.CyclePalette)).Colours);
    }
}

public class KeyboardLightingTests
{
    private static (KeyboardLighting L, FakeKeyboard K, Rig R, MemoryLightingStateStore S) Make(bool experimental = true)
    {
        var r = Shibela.Create(experimental: experimental, start: true);
        var k = new FakeKeyboard();
        var s = new MemoryLightingStateStore();
        var l = new KeyboardLighting(r.Broker.Profile, k, s, r.Checks, r.Processes, () => r.Broker.ExperimentalEnabled, r.Clock);
        return (l, k, r, s);
    }

    [Fact]
    public void StartRunsR1AndSavesTheFactoryStateOnce()
    {
        var (l, k, _, s) = Make();
        Assert.True(l.Start());
        Assert.Equal("010A", l.Firmware);
        Assert.True(l.CheckPassed(CheckIds.R1));
        Assert.Equal(k.State, s.Factory);
        Assert.All(k.Sent, b => Assert.Equal(0x01, b[0]));

        k.State[2] = 2;
        l.RunR1();
        Assert.Equal(1, s.Factory![2]);
    }

    [Fact]
    public void MissingControllerHidesTheFeature()
    {
        var (l, k, _, _) = Make();
        k.Missing = true;
        Assert.False(l.Start());
        Assert.False(l.Status().Available);
        Assert.Empty(k.Sent);
    }

    [Fact]
    public void ApplyNeedsExperimentalAndNoLedKeeper()
    {
        var (l, k, r, _) = Make(experimental: false);
        l.Start();
        var s = new LightingSettings(LightingEffect.Static, 1, 10, [new Rgb(0, 255, 0)]);
        Assert.Throws<WriteRefusedException>(() => l.Apply(s));
        r.Settings.ExperimentalControlsForBoard = Shibela.Board;
        r.Processes.RunningNames.Add("LEDKeeper2");
        Assert.Contains("LEDKeeper2", Assert.Throws<WriteRefusedException>(() => l.Apply(s)).Message);
        Assert.DoesNotContain(k.Sent, b => b[0] == 0x02);
        r.Processes.RunningNames.Clear();
        l.Apply(s);
        Assert.Equal(new byte[] { 1, 1, 10, 1, 0, 255, 0 }, k.State.Skip(2).Take(7));
    }

    [Fact]
    public void WithoutR2SpeedAndBrightnessStayFixed()
    {
        var (l, k, _, _) = Make();
        l.Start();
        l.Apply(new LightingSettings(LightingEffect.Breathing, 2, 3, [new Rgb(9, 9, 9)]));
        Assert.Equal(1, k.State[3]);
        Assert.Equal(10, k.State[4]);
        l.RecordR2(true);
        l.Apply(new LightingSettings(LightingEffect.Breathing, 2, 3, [new Rgb(9, 9, 9)]));
        Assert.Equal(2, k.State[3]);
        Assert.Equal(3, k.State[4]);
    }

    [Fact]
    public void FailedStateReadRefusesTheWrite()
    {
        var (l, k, _, _) = Make();
        l.Start();
        k.FailQueries = true;
        Assert.Throws<WriteRefusedException>(() => l.Apply(new LightingSettings(LightingEffect.Static, 1, 10, [new Rgb(1, 1, 1)])));
        Assert.DoesNotContain(k.Sent, b => b[0] == 0x02);
    }

    [Fact]
    public void RestoreFactoryWritesTheSavedState()
    {
        var (l, k, _, _) = Make();
        l.Start();
        var factory = k.State.ToArray();
        l.Apply(new LightingSettings(LightingEffect.Rainbow, 1, 10, []));
        l.RestoreFactory();
        Assert.Equal(factory, k.State);
    }

    [Fact]
    public void R2DemoRestoresThePreviousState()
    {
        var (l, k, _, _) = Make();
        l.Start();
        var before = k.State.ToArray();
        var steps = new List<string>();
        l.RunR2Demo(steps.Add);
        Assert.Equal(6, steps.Count);
        Assert.Equal(before, k.State);
    }

    [Fact]
    public void ReapplyReopensAndResendsTheLastState()
    {
        var (l, k, _, _) = Make();
        l.Start();
        l.Apply(new LightingSettings(LightingEffect.Static, 1, 10, [new Rgb(0, 0, 255)]));
        var applied = k.State.ToArray();
        k.State[2] = 0; // the keyboard forgot after sleep
        var opens = k.Opens;
        l.Reapply();
        Assert.True(k.Opens > opens);
        Assert.Equal(applied, k.State);
    }

    [Fact]
    public void NeverSendsAnythingButQueriesAndSets()
    {
        var (l, k, _, _) = Make();
        l.Start();
        l.RecordR2(true);
        l.Apply(new LightingSettings(LightingEffect.ColourCycle, 0, 5, []));
        l.RunR2Demo(_ => { });
        l.RestoreFactory();
        Assert.All(k.Sent, b =>
        {
            Assert.True(b[0] is 0x01 or 0x02);
            if (b[0] == 0x01) Assert.True(b[1] == 0x91 && b[2] is 0x01 or 0x02);
        });
    }
}
