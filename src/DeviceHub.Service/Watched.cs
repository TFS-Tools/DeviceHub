using System.Runtime.InteropServices;

namespace DeviceHub.Service;

// A program that the service started through Windows. .NET gives the exit code only for
// programs that it started itself, so the service keeps the handle from the start.
public sealed class Watched(IntPtr handle, int id) : IDisposable
{
    private IntPtr _handle = handle;

    public int Id => id;

    public bool Ended(out int exitCode)
    {
        exitCode = 0;
        if (_handle == IntPtr.Zero || WaitForSingleObject(_handle, 0) != 0)
            return false;
        exitCode = GetExitCodeProcess(_handle, out var code) ? unchecked((int)code) : -1;
        return true;
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
            CloseHandle(handle);
    }

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr handle, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
