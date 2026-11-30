using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HHelper.Core.Platform;

/// <summary>Battery state from GetSystemPowerStatus and CallNtPowerInformation(SystemBatteryState).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBatteryMonitor : IBatteryMonitor
{
    private const int SystemBatteryState = 5;

    public BatterySample Read()
    {
        GetSystemPowerStatus(out var sps);
        var buffer = new byte[32];
        var ok = CallNtPowerInformation(SystemBatteryState, IntPtr.Zero, 0, buffer, (uint)buffer.Length) == 0;
        var ac = ok ? buffer[0] != 0 : sps.ACLineStatus == 1;
        var present = ok ? buffer[1] != 0 : (sps.BatteryFlag & 128) == 0;
        var charging = ok ? buffer[2] != 0 : (sps.BatteryFlag & 8) != 0;
        var max = ok ? BitConverter.ToInt32(buffer, 8) : 0;
        var remaining = ok ? BitConverter.ToInt32(buffer, 12) : 0;
        var rate = ok ? BitConverter.ToInt32(buffer, 16) : 0;
        var percent = sps.BatteryLifePercent == 255 ? (max > 0 ? (int)Math.Round(100.0 * remaining / max) : 0) : sps.BatteryLifePercent;
        return new BatterySample(ac, present, percent, charging, rate, remaining, max);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputLength, [Out] byte[] output, uint outputLength);
}

/// <summary>Reads (never writes) the critical battery level and action of the active power plan.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPowerPolicy : IPowerPolicy
{
    private static readonly Guid SubgroupBattery = new("e73a048d-bf27-4f12-9731-8b2076e8891f");
    private static readonly Guid CriticalLevel = new("9a66d8d7-4ff7-4ef9-b5a2-5a326ca2a469");
    private static readonly Guid CriticalAction = new("637ea02f-bbcb-4015-8e2c-a1c7b9c0b546");

    public CriticalBatteryPolicy? ReadCriticalBattery()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var schemePtr) != 0) return null;
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            var sub = SubgroupBattery;
            var level = CriticalLevel;
            var action = CriticalAction;
            if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref level, out var l) != 0) return null;
            if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref action, out var a) != 0) return null;
            return new CriticalBatteryPolicy((int)l, (int)a);
        }
        finally { LocalFree(schemePtr); }
    }

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr mem);
}

/// <summary>A "system required" power request for the lifetime of a calibration run.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsKeepAwake : IKeepAwake
{
    private const int PowerRequestSystemRequired = 1;
    private IntPtr _request = IntPtr.Zero;

    public void Acquire(string reason)
    {
        if (_request != IntPtr.Zero) return;
        var ctx = new ReasonContext { Version = 0, Flags = 1 /* POWER_REQUEST_CONTEXT_SIMPLE_STRING */, SimpleReasonString = reason };
        _request = PowerCreateRequest(ref ctx);
        if (_request == new IntPtr(-1)) { _request = IntPtr.Zero; return; }
        PowerSetRequest(_request, PowerRequestSystemRequired);
    }

    public void Release()
    {
        if (_request == IntPtr.Zero) return;
        PowerClearRequest(_request, PowerRequestSystemRequired);
        CloseHandle(_request);
        _request = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll")] private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll")] private static extern bool PowerClearRequest(IntPtr request, int type);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Counts present devices in the Camera and Imaging device classes.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCameraProbe : ICameraProbe
{
    private static readonly Guid CameraClass = new("ca3e7ab9-b4c3-4ae6-8251-579ef933890f");
    private static readonly Guid ImageClass = new("6bdd1fc6-810f-11d0-bec7-08002be2092f");
    private const uint DigcfPresent = 0x2;

    public int PresentCameraCount() => Count(CameraClass) + Count(ImageClass);

    private static int Count(Guid cls)
    {
        var set = SetupDiGetClassDevsW(ref cls, null, IntPtr.Zero, DigcfPresent);
        if (set == new IntPtr(-1)) return 0;
        try
        {
            var n = 0;
            var data = new SpDevinfoData { cbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
            while (SetupDiEnumDeviceInfo(set, (uint)n, ref data)) n++;
            return n;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid cls, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevinfoData data);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}
