using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;

namespace DeviceHub.SystemHost;

internal static class Dispatcher
{
    public const string PipeName = "DeviceHub.SystemHost";

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceHub");

    private static readonly HashSet<string> Scripts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Enable-HeadsetEqualizer.ps1",
        "Enable-CorsairOutputEffects.ps1",
    };

    public static readonly string[] Calls =
    [
        "ping", "caps", "system.get", "system.cpu", "system.memory", "system.board", "system.os", "system.disks", "cpu.temp", "gpu.fan.set", "gpu.fan.guard", "script.run", "file.write", "input.wheel", "codeshell.start", "stop",
    ];

    public static volatile string CpuText = "";
    public static volatile bool Stopping;
    // When somebody last asked for a sensor, and the signal to read them again.
    public static long SensorsAsked = Environment.TickCount64;
    public static readonly AutoResetEvent Wake = new(false);
    public static volatile string InventoryJson = "{}";
    public static IList<IHardware>? Sensors;
    private static readonly FanGuard Fans = new((index, name) => GpuFans.Apply(true, 0, index, name));

    // Older builds exchanged everything through files in the app folder; the
    // app must not mistake those leftovers for a live host.
    public static void RemoveLegacyFiles()
    {
        foreach (var name in new[] { "cpu-package.txt", "host-status.json", "system-inventory.json", "gpu-fan-request.txt", "gpu-fan-result.txt" })
        {
            try { File.Delete(Path.Combine(Folder, name)); } catch { }
        }

        foreach (var name in new[] { "host-in", "host-out" })
        {
            try { Directory.Delete(Path.Combine(Folder, name), recursive: true); } catch { }
        }
    }

    // Nobody is looking: the sensors rest.
    public const int SensorsIdleMs = 10_000;
    public static bool SensorsWanted => Environment.TickCount64 - Interlocked.Read(ref SensorsAsked) <= SensorsIdleMs;

    public static void Start()
    {
        for (var i = 0; i < 4; i++)
            new Thread(Serve) { IsBackground = true, Name = "SystemHost pipe " + i }.Start();
        new Thread(GuardFans) { IsBackground = true, Name = "SystemHost fan guard" }.Start();
    }

    private static void GuardFans()
    {
        while (true)
        {
            try { Fans.Check(); } catch { }
            Thread.Sleep(1000);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint processId);

    // One request per connection: a JSON line in, a JSON line out. Only the
    // signed-in user (the same account that elevated this host) may connect.
    private static void Serve()
    {
        var user = WindowsIdentity.GetCurrent().User!;
        while (true)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
                using var pipe = NamedPipeServerStreamAcl.Create(
                    PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
                pipe.WaitForConnection();
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                var client = GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) ? (int)processId : 0;
                var reply = Answer(reader.ReadLine(), client);
                pipe.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n"));
                pipe.Flush();
                pipe.WaitForPipeDrain();
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
    }

    private static Reply Answer(string? json, int client)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            var seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt64(out var number) ? number : 0;
            var call = root.TryGetProperty("call", out var callEl) ? callEl.GetString() ?? "" : "";
            var reply = Handle(call, root, InventoryJson, CpuText, client);
            reply.Seq = seq;
            return reply;
        }
        catch (Exception ex)
        {
            return new Reply { Error = ex.Message };
        }
    }

    private static Reply Handle(string call, JsonElement root, string inventoryJson, string cpuText, int client)
    {
        if (call.Equals("ping", StringComparison.OrdinalIgnoreCase))
            return Ok("pong");
        if (call.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            if (Fans.Watching)
                return new Reply { Error = "The fans are being watched." };
            Stopping = true;
            Wake.Set();
            return Ok("ok");
        }

        if (call.StartsWith("system.", StringComparison.OrdinalIgnoreCase) || call.Equals("cpu.temp", StringComparison.OrdinalIgnoreCase))
        {
            if (Environment.TickCount64 - Interlocked.Exchange(ref SensorsAsked, Environment.TickCount64) > SensorsIdleMs)
                Wake.Set();
        }

        if (call.Equals("caps", StringComparison.OrdinalIgnoreCase))
            return Ok(JsonSerializer.Serialize(new { calls = Calls, modules = Array.Empty<string>() }));
        if (call.Equals("system.get", StringComparison.OrdinalIgnoreCase))
            return Ok(inventoryJson);
        if (call.StartsWith("system.", StringComparison.OrdinalIgnoreCase) && Sensors is not null)
            return Ok(Inventory.Section(Sensors, call["system.".Length..]));
        if (call.Equals("cpu.temp", StringComparison.OrdinalIgnoreCase))
            return Ok(cpuText);
        // "gpu.fan.guard" is for a program that writes the fans itself.
        var setFans = call.Equals("gpu.fan.set", StringComparison.OrdinalIgnoreCase);
        if (setFans || call.Equals("gpu.fan.guard", StringComparison.OrdinalIgnoreCase))
        {
            var auto = root.TryGetProperty("auto", out var autoEl) && autoEl.ValueKind == JsonValueKind.True;
            var duty = root.TryGetProperty("duty", out var dutyEl) && dutyEl.TryGetInt32(out var percent) ? percent : 0;
            var index = root.TryGetProperty("index", out var indexEl) && indexEl.TryGetInt32(out var gpuIndex) ? gpuIndex : 0;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            var status = Fans.Write(auto, index, name, client, () => setFans ? GpuFans.Apply(auto, duty, index, name) : 0);
            return status == 0
                ? new Reply { Ok = true, Status = status, Body = JsonSerializer.Serialize(new { auto, duty, applied = true }) }
                : new Reply { Status = status, Error = call + " failed " + status };
        }

        if (call.Equals("script.run", StringComparison.OrdinalIgnoreCase))
            return RunScript(
                root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null,
                root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null);
        if (call.Equals("input.wheel", StringComparison.OrdinalIgnoreCase))
        {
            var delta = root.TryGetProperty("delta", out var deltaEl) && deltaEl.TryGetInt32(out var wheel) ? wheel : 0;
            var horizontal = root.TryGetProperty("horizontal", out var horizontalEl) && horizontalEl.ValueKind == JsonValueKind.True;
            return WheelInput.Send(delta, horizontal) ? Ok("ok") : new Reply { Error = "SendInput refused the wheel." };
        }

        if (call.Equals("file.write", StringComparison.OrdinalIgnoreCase))
            return WriteAllowed(
                root.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null,
                root.TryGetProperty("text", out var textEl) ? textEl.GetString() : null);
        if (call.Equals("codeshell.start", StringComparison.OrdinalIgnoreCase))
            return StartCodeShell();
        return new Reply { Error = "Host call '" + call + "' is not provided by SystemHost." };
    }

    private static Reply StartCodeShell()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "DeviceHub.CodeShell.exe");
        if (!File.Exists(exe))
            return new Reply { Error = "Code shell is missing." };
        if (Process.GetProcessesByName("DeviceHub.CodeShell").Length == 0)
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
        }

        return Ok("ok");
    }

    private static Reply RunScript(string? name, string? id)
    {
        var file = Path.GetFileName(name ?? "");
        if (!Scripts.Contains(file))
            return new Reply { Error = "Script '" + file + "' is not allowed." };
        var path = Path.Combine(AppContext.BaseDirectory, "scripts", file);
        if (!File.Exists(path))
            return new Reply { Error = "Script " + file + " is missing beside SystemHost." };
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(path);
        if (!string.IsNullOrWhiteSpace(id))
        {
            start.ArgumentList.Add("-EndpointId");
            start.ArgumentList.Add(id);
        }

        using var process = Process.Start(start);
        if (process is null)
            return new Reply { Error = "PowerShell did not start." };
        if (!process.WaitForExit(30000))
        {
            try { process.Kill(true); } catch { }
            return new Reply { Error = file + " timed out." };
        }

        return process.ExitCode == 0
            ? Ok("ok")
            : new Reply { Status = process.ExitCode, Error = file + " exited " + process.ExitCode };
    }

    private static Reply WriteAllowed(string? path, string? text)
    {
        if (string.IsNullOrWhiteSpace(path) || text is null)
            return new Reply { Error = "file.write needs path and text." };
        var full = Path.GetFullPath(path);
        if (!AllowedWrite(full))
            return new Reply { Error = "SystemHost will not write " + Path.GetFileName(full) + "." };
        Directory.CreateDirectory(Path.GetDirectoryName(full) ?? full);
        File.WriteAllText(full, text);
        return Ok(full);
    }

    private static bool AllowedWrite(string path)
    {
        var name = Path.GetFileName(path);
        if (name is not ("config.txt" or "devicehub.txt" or "devicehub-mic.txt"))
            return false;
        var folder = Path.GetDirectoryName(path) ?? "";
        return folder.Contains(Path.Combine("Equalizer APO", "config"), StringComparison.OrdinalIgnoreCase);
    }

    private static Reply Ok(string body) => new() { Ok = true, Body = body };

    public sealed class Reply
    {
        public long Seq { get; set; }
        public bool Ok { get; set; }
        public int Status { get; set; }
        public string? Error { get; set; }
        public string? Body { get; set; }
    }
}
