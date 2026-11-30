namespace HHelper.Core.Broker;

/// <summary>
/// Hard safety rules that hold no matter what a profile says (spec part 1 section 2, part 2 section 9).
/// Profiles are data and can be edited by anyone; these checks are code and are the last line.
/// </summary>
public static class SafetyRules
{
    /// <summary>MSI_AP: reading instance 1 makes the firmware write EC state (part 1, rule 2).</summary>
    public static readonly Guid MsiAp = new("A1753D7C-B621-DE4A-B41A-55716A0ECE7A");

    /// <summary>MSI_Software: instance 2 is the event code register (part 1, rule 3).</summary>
    public static readonly Guid MsiSoftware = new("24418D6A-0A79-524C-9AB1-18B78CA68CE7");

    /// <summary>MSI_Power: instance 0 is a whole byte of flags and stays read-only (part 1 rule 5, part 2 section 9).</summary>
    public static readonly Guid MsiPower = new("2D3CBA6C-1C9C-7F41-B54C-F5D5D580D482");

    /// <summary>MSI_Device: instance 0 holds the webcam bit and a GPU-related bit.</summary>
    public static readonly Guid MsiDevice = new("4AFBD56B-9F91-8F49-81F5-995BA73822AF");

    public static readonly Guid MsiCpu = new("BD2A216F-2FB9-A640-B807-DDDBAD656891");
    public static readonly Guid MsiVga = new("1EC3EC7A-1E9B-E74A-9026-CF122B0BBD21");
    public static readonly Guid MsiSystem = new("A1753D7B-B621-DE4A-B41A-55716A0ECE7A");

    /// <summary>
    /// First 32 bits of GUIDs H-Helper must never open: the MSI_ACPI method class (not backed
    /// by firmware on MS-158L) and AMD's tuning interface (part 1 section 1.2).
    /// </summary>
    private static readonly uint[] ForbiddenGuidPrefixes = [0xABBC0F6E, 0xABBC0F6A];

    public static bool IsForbiddenGuid(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);
        var data1 = BitConverter.ToUInt32(bytes[..4]);
        return ForbiddenGuidPrefixes.Contains(data1);
    }

    /// <summary>Instances that may never be read or written.</summary>
    public static bool IsForbiddenInstance(Guid guid, int instance)
        => IsForbiddenGuid(guid)
           || (guid == MsiAp && instance == 1)
           || (guid == MsiSoftware && instance == 2);

    /// <summary>The most a profile may allow for one instance. Null means never writable.</summary>
    public sealed record WriteCeiling(byte? Mask, IReadOnlySet<byte>? Values, int? Min, int? Max);

    /// <summary>
    /// The write ceiling: the only instances and bits code will ever write, whatever a profile claims.
    /// <list type="bullet">
    /// <item>MSI_System 7, performance mode: whole byte, one of 0xC0, 0xC1, 0xC2, 0xC4 (never 0xC3, 0xC5, 0xC6).</item>
    /// <item>MSI_System 9, fan mode: bits 7, 6 and 4 only.</item>
    /// <item>MSI_CPU and MSI_VGA 11..16, fan speed points: 0..100. Thresholds and the seventh point stay read-only.</item>
    /// <item>MSI_Device 0: bit 1 (webcam) only.</item>
    /// <item>MSI_AP 0: bit 0 (forced discharge) only.</item>
    /// </list>
    /// </summary>
    public static WriteCeiling? CeilingFor(Guid guid, int instance)
    {
        if (guid == MsiSystem && instance == 7) return new(null, new HashSet<byte> { 0xC0, 0xC1, 0xC2, 0xC4 }, null, null);
        if (guid == MsiSystem && instance == 9) return new(0xD0, null, null, null);
        if ((guid == MsiCpu || guid == MsiVga) && instance is >= 11 and <= 16) return new(null, null, 0, 100);
        if (guid == MsiDevice && instance == 0) return new(0x02, null, null, null);
        if (guid == MsiAp && instance == 0) return new(0x01, null, null, null);
        return null;
    }

    /// <summary>True if a whole-byte write of <paramref name="value"/> is within the ceiling.</summary>
    public static bool AllowsValue(Guid guid, int instance, byte value)
    {
        var c = CeilingFor(guid, instance);
        if (c is null || c.Mask is not null) return false;
        if (c.Values is not null) return c.Values.Contains(value);
        return value >= c.Min && value <= c.Max;
    }

    /// <summary>True if changing exactly the bits in <paramref name="changedBits"/> is within the ceiling.</summary>
    public static bool AllowsBits(Guid guid, int instance, byte changedBits)
    {
        var c = CeilingFor(guid, instance);
        return c?.Mask is byte mask && (changedBits & ~mask) == 0;
    }
}
