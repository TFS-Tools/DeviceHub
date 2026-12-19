using System.Diagnostics;

namespace DeviceHub.Core;

// DeviceHub can run with administrator rights. Programs, folders and pages that it opens
// for the user must not get them: Explorer opens them with the rights of the desktop.
public static class Launch
{
    public static void Open(string target) => Process.Start(Info(target, Elevation.IsAdmin))?.Dispose();

    public static ProcessStartInfo Info(string target, bool admin)
    {
        if (!admin)
            return new ProcessStartInfo { FileName = target, UseShellExecute = true };
        var start = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
        start.ArgumentList.Add(target);
        return start;
    }
}
