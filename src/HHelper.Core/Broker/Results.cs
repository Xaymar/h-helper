namespace HHelper.Core.Broker;

/// <summary>A raw reading; null when the read failed. Units are only attached once the spec confirms them.</summary>
public sealed record Telemetry(
    DateTimeOffset At,
    int? CpuTemperatureC,
    int? GpuTemperatureC,
    int? CpuFanDuty,
    int? GpuFanDuty,
    TachReading CpuFanTach,
    TachReading GpuFanTach,
    bool? OnAc);

/// <summary>Raw tachometer value (part 1, 3.7). The RPM conversion is unknown; never invent one.</summary>
public sealed record TachReading(int? Raw, bool Unstable)
{
    public override string ToString() => Unstable ? "unstable" : Raw?.ToString() ?? "n/a";
}

public sealed record RawValue(string Feature, string Block, int Instance, int? Value, string? Spec, string? Note);

public sealed record Diagnostics(
    string ProfileId,
    string BoardId,
    string? EcFirmware,
    int? ModeA,
    int? ModeB,
    int? DeviceFlags,
    int? DeviceCaps,
    int? DisplayBrightness,
    int? KeyboardBacklight,
    int? PerformanceRaw,
    int? FanModeRaw,
    int? ForcedDischargeRaw,
    string GraphicsMode,
    string? WmiInstanceBase);

/// <summary>A decoded MSI event (part 1, 3.8). Group is null for codes the profile does not know.</summary>
public sealed record MsiEvent(DateTimeOffset At, byte Code, byte Argument, string? Group)
{
    public override string ToString()
        => $"{At:HH:mm:ss} code 0x{Code:X2} arg 0x{Argument:X2} {(Group ?? "unknown")}";
}

/// <summary>Performance mode as read. Name is null when the byte is not a known mode.</summary>
public sealed record PerformanceReading(byte? Raw, string? Name);

public enum FanMode
{
    Auto,
    Silent,
    Custom,
}

/// <summary>Fan mode as read, with the raw byte for diagnostics.</summary>
public sealed record FanModeReading(byte? Raw, FanMode? Mode);

/// <summary>Whether a feature can be used now, and if not, why.</summary>
public sealed record FeatureStatus(bool Available, string? Reason)
{
    public static readonly FeatureStatus Ok = new(true, null);
    public static FeatureStatus No(string reason) => new(false, reason);
}

/// <summary>Features whose writes are gated by checks, the experimental switch and MSI Center.</summary>
public enum Feature
{
    PerformanceMode,
    FanModeAuto,
    FanModeSilent,
    FanCurve,
    Webcam,
    Calibration,
}

public sealed class WriteRefusedException(string message) : Exception(message);

public sealed class WriteVerifyFailedException(string message) : Exception(message);
