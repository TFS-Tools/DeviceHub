using System.Diagnostics;

namespace DeviceHub.Core;

// Installs DeviceHub to Program Files and registers the DeviceHub Service there. The
// service runs as LocalSystem and starts DeviceHub with administrator rights, so both
// must live where only administrators can change them.
public static class ServiceSetup
{
    public const string InstallArgument = "--install-service";
    public const string RemoveArgument = "--remove-service";

    public static string Target { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DeviceHub");

    // Files of the old helper programs and of earlier builds are not copied.
    private static readonly string[] Leftovers = ["DeviceHub.SystemHost.", "DeviceHub.CodeShell.", "DeviceHub.ModuleHost.", "DeviceHub.CpuHost.", "DeviceHub.MonitorHost."];

    public static bool Copied(string relative)
    {
        var name = Path.GetFileName(relative);
        return !name.Contains(".old", StringComparison.OrdinalIgnoreCase)
            && !Leftovers.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // Asks Windows for administrator rights and waits for the installer.
    public static (bool Ok, string Message) RunElevated(string argument)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath ?? "DeviceHub.exe", argument)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
            if (process is null)
                return (false, "The installer did not start.");
            process.WaitForExit();
            return process.ExitCode == 0 ? (true, "") : (false, File.Exists(LogPath) ? File.ReadAllText(LogPath).Trim() : "The installer ended with " + process.ExitCode + ".");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, "Windows did not get permission.");
        }
    }

    private static string LogPath => Path.Combine(Path.GetTempPath(), "DeviceHub-service-setup.txt");

    public static int Install(string source)
    {
        try
        {
            Report("");
            if (!Elevation.IsAdmin)
                return Fail("The installer needs administrator rights.");
            Sc("stop", ServiceClient.ServiceName);
            WaitStopped();
            StopRunning(Target);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (!Copied(relative))
                    continue;
                var to = Path.Combine(Target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to, overwrite: true);
            }

            var service = "\"" + Path.Combine(Target, "DeviceHub.Service.exe") + "\"";
            if (ServiceClient.Installed)
                Sc("config", ServiceClient.ServiceName, "binPath=", service, "start=", "auto");
            else if (Sc("create", ServiceClient.ServiceName, "binPath=", service, "start=", "auto", "DisplayName=", "DeviceHub Service") != 0)
                return Fail("The service was not created.");
            Sc("description", ServiceClient.ServiceName, "Starts DeviceHub with administrator rights and gives the graphics card its fans back if DeviceHub ends.");
            Sc("failure", ServiceClient.ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/5000/restart/60000");
            if (Sc("start", ServiceClient.ServiceName) != 0)
                return Fail("The service did not start.");
            MoveAutostart(Path.Combine(Target, "DeviceHub.exe"));
            return 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    public static int Remove()
    {
        try
        {
            Report("");
            if (!Elevation.IsAdmin)
                return Fail("Removing the service needs administrator rights.");
            Sc("stop", ServiceClient.ServiceName);
            WaitStopped();
            Sc("delete", ServiceClient.ServiceName);
            return 0;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    // DeviceHub in Program Files and the old helpers, which the new files replace.
    private static void StopRunning(string folder)
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var old = process.ProcessName is "DeviceHub.SystemHost" or "DeviceHub.CodeShell" or "DeviceHub.ModuleHost";
                    var path = old ? "" : process.MainModule?.FileName ?? "";
                    if (process.Id == Environment.ProcessId)
                        continue;
                    if (old || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                }
            }
        }
    }

    // The start with Windows then asks the service for DeviceHub with administrator rights.
    private static void MoveAutostart(string exe)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        if (key?.GetValue("DeviceHub") is not string command)
            return;
        var minimized = command.Contains("--minimized", StringComparison.OrdinalIgnoreCase);
        key.SetValue("DeviceHub", "\"" + exe + "\"" + (minimized ? " --minimized" : ""));
    }

    private static void WaitStopped()
    {
        var until = Environment.TickCount64 + 15000;
        while (Environment.TickCount64 < until && ServiceClient.Installed && Query().Contains("RUNNING", StringComparison.Ordinal))
            Thread.Sleep(250);
    }

    private static string Query()
    {
        var start = new ProcessStartInfo("sc.exe", "query " + ServiceClient.ServiceName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }

    private static int Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo("sc.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static int Fail(string message)
    {
        Report(message);
        return 1;
    }

    private static void Report(string message)
    {
        try { File.WriteAllText(LogPath, message); } catch { }
    }
}
