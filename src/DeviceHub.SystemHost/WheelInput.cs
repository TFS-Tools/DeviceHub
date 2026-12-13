using System.Runtime.InteropServices;

namespace DeviceHub.SystemHost;

// Elevated windows ignore input injected by the normal-rights app, so the app
// forwards wheel notches here when one is under the cursor. Wheel only.
internal static class WheelInput
{
    public static bool Send(int delta, bool horizontal)
    {
        if (delta == 0)
            return true;
        var input = new Input
        {
            Type = 0,
            Mi = new MouseInput
            {
                MouseData = unchecked((uint)Math.Clamp(delta, -2400, 2400)),
                Flags = horizontal ? 0x1000u : 0x0800u,
            },
        };
        return SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
