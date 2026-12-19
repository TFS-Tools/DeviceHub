using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeviceHub.Service;

// Starts a program on the desktop of a signed-in user with that user's full rights: the
// administrator half of the split token Windows gives an administrator at sign-in.
internal static class Launcher
{
    private const int TokenElevationType = 18;
    private const int TokenLinkedToken = 19;
    private const int Limited = 3;

    public static Watched? Elevated(int session, string app, string arguments, string folder, out string error)
    {
        error = "";
        IntPtr user = IntPtr.Zero, full = IntPtr.Zero, primary = IntPtr.Zero, environment = IntPtr.Zero;
        try
        {
            if (!Native.WTSQueryUserToken((uint)session, out user))
                return Fail(out error, "nobody is signed in");
            var token = user;
            if (Native.GetTokenInformation(user, TokenElevationType, out var type, sizeof(int), out _) && type == Limited
                && Native.GetLinkedToken(user, TokenLinkedToken, out full, IntPtr.Size, out _))
                token = full;
            // A standard user has no administrator half. DeviceHub then runs without it.
            if (!Native.DuplicateTokenEx(token, 0x02000000, IntPtr.Zero, 2, 1, out primary))
                return Fail(out error, "the token was not copied");
            if (!Native.CreateEnvironmentBlock(out environment, primary, false))
                environment = IntPtr.Zero;
            var startup = new Native.StartupInfo { Size = Marshal.SizeOf<Native.StartupInfo>(), Desktop = @"winsta0\default" };
            var command = "\"" + app + "\"" + (arguments.Length > 0 ? " " + arguments : "");
            if (!Native.CreateProcessAsUser(primary, app, command, IntPtr.Zero, IntPtr.Zero, false, 0x00000400, environment, folder, ref startup, out var info))
                return Fail(out error, "CreateProcessAsUser failed");
            Native.CloseHandle(info.Thread);
            return new Watched(info.Process, info.ProcessId);
        }
        finally
        {
            if (environment != IntPtr.Zero)
                Native.DestroyEnvironmentBlock(environment);
            foreach (var handle in new[] { primary, full, user })
            {
                if (handle != IntPtr.Zero)
                    Native.CloseHandle(handle);
            }
        }
    }

    private static Watched? Fail(out string error, string what)
    {
        error = what + " (" + new Win32Exception(Marshal.GetLastWin32Error()).Message + ")";
        return null;
    }
}

internal static class Native
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ProcessIdToSessionId(uint processId, out uint session);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    public static extern bool WTSQueryUserToken(uint session, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int length, out int returned);

    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "GetTokenInformation")]
    public static extern bool GetLinkedToken(IntPtr token, int infoClass, out IntPtr value, int length, out int returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);

    [DllImport("userenv.dll", SetLastError = true)]
    public static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    public static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessAsUser(IntPtr token, string application, string commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int id);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] buffer, ref int size);

    public static string Image(int processId)
    {
        var process = OpenProcess(0x1000, false, processId);
        if (process == IntPtr.Zero)
            return "";
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, size) : "";
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInfo
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }
}
