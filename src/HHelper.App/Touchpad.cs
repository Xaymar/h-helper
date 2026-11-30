using System.Runtime.InteropServices;

namespace HHelper.App;

/// <summary>
/// Touchpad toggle (spec part 2, 3.1): the Windows precision-touchpad shortcut Left Ctrl + Left Win + F24,
/// sent as one input sequence from the user's session. The state cannot be read, so this is an action, not a switch.
/// </summary>
internal static class Touchpad
{
    private const ushort VkLControl = 0xA2, VkLWin = 0x5B, VkF24 = 0x87;
    private const uint InputKeyboard = 1, KeyEventFKeyUp = 0x0002, KeyEventFExtendedKey = 0x0001;

    public static void Toggle()
    {
        var inputs = new[]
        {
            Key(VkLControl, false), Key(VkLWin, false), Key(VkF24, false),
            Key(VkF24, true), Key(VkLWin, true), Key(VkLControl, true),
        };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != inputs.Length)
            throw new InvalidOperationException($"Windows accepted {sent} of {inputs.Length} key events (error {Marshal.GetLastWin32Error()}).");
    }

    private static Input Key(ushort vk, bool up) => new()
    {
        Type = InputKeyboard,
        Ki = new KeybdInput { Vk = vk, Flags = (up ? KeyEventFKeyUp : 0) | (vk == VkLWin ? KeyEventFExtendedKey : 0) },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeybdInput Ki;
        [FieldOffset(8)] public MouseInput Mi; // sizes the union so cbSize matches on 64-bit
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
