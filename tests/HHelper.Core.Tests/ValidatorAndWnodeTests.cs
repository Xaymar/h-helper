using System.Buffers.Binary;
using HHelper.Core.Broker;
using HHelper.Core.Wmi;

namespace HHelper.Core.Tests;

public class FanCurveValidatorTests
{
    // Shibela's live CPU table.
    private static readonly FanCurve Factory = new([55, 64, 73, 76, 82, 88], [38, 43, 48, 54, 60, 70], 85);

    [Fact]
    public void FactoryCurveIsValid() => Assert.Null(FanCurveValidator.Validate(Factory.Speeds, Factory, 10));

    [Fact]
    public void FasterCurveIsValid() => Assert.Null(FanCurveValidator.Validate([50, 55, 60, 70, 80, 100], Factory, 10));

    [Fact]
    public void QuieterWithinMarginIsValid() => Assert.Null(FanCurveValidator.Validate([38, 38, 38, 44, 50, 70], Factory, 10));

    [Theory]
    [InlineData(new byte[] { 38, 43, 48, 54, 60 }, "Expected 6")]
    [InlineData(new byte[] { 38, 43, 48, 54, 60, 101 }, "above 100")]
    [InlineData(new byte[] { 38, 43, 40, 54, 60, 70 }, "must not be lower")]
    [InlineData(new byte[] { 30, 43, 48, 54, 60, 70 }, "factory minimum")]
    [InlineData(new byte[] { 38, 43, 48, 43, 60, 70 }, "must not be lower")]
    [InlineData(new byte[] { 38, 38, 38, 38, 38, 70 }, "points below")]
    [InlineData(new byte[] { 38, 43, 48, 54, 60, 69 }, "last point")]
    public void BadSpeeds(byte[] speeds, string reason)
        => Assert.Contains(reason, FanCurveValidator.Validate(speeds, Factory, 10));
}

public class WnodeTests
{
    private static byte[] Header(int size, uint flags)
    {
        var b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), flags);
        return b;
    }

    [Fact]
    public void ParsesSingleInstance()
    {
        var b = Header(80, Wnode.FlagSingleInstance);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(56), 72); // DataBlockOffset
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 4);  // SizeDataBlock
        b[72] = 0x3C;
        Assert.Equal(new byte[] { 0x3C, 0, 0, 0 }, Wnode.FirstInstanceData(b));
    }

    [Fact]
    public void ParsesAllDataFixedSize()
    {
        var b = Header(80, Wnode.FlagAllData | Wnode.FlagFixedInstanceSize);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(48), 64); // DataBlockOffset
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52), 1);  // InstanceCount
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 4);  // FixedInstanceSize
        b[64] = 0x62; b[65] = 0x01;
        Assert.Equal(new byte[] { 0x62, 0x01, 0, 0 }, Wnode.FirstInstanceData(b));
    }

    [Fact]
    public void ParsesAllDataVariableSize()
    {
        var b = Header(88, Wnode.FlagAllData);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(52), 1);  // InstanceCount
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 80); // OffsetInstanceDataAndLength[0].Offset
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(64), 2);  // .Length
        b[80] = 0x60; b[81] = 0x03;
        Assert.Equal(new byte[] { 0x60, 0x03 }, Wnode.FirstInstanceData(b));
    }

    [Fact]
    public void RejectsOutOfBoundsOffsets()
    {
        var b = Header(64, Wnode.FlagSingleInstance);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(56), 60);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(60), 8);
        Assert.Throws<FormatException>(() => Wnode.FirstInstanceData(b));
        Assert.Throws<FormatException>(() => Wnode.FirstInstanceData(new byte[10]));
    }
}
