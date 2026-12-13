using System.Runtime.InteropServices;

namespace DeviceHub.Core;

public static class UserIdle
{
    public static readonly TimeSpan SleepAfter = TimeSpan.FromMinutes(5);

    public static bool IsIdle(TimeSpan? duration = null)
    {
        var info = new LastInputInfo { Size = Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return false;
        var idle = unchecked(Environment.TickCount - (int)info.Time);
        return idle >= (duration ?? SleepAfter).TotalMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public int Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
