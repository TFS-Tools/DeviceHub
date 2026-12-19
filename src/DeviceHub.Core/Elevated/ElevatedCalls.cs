using System.Diagnostics;
using System.Text.Json;
using Reply = DeviceHub.Core.HostReply;

namespace DeviceHub.Core;

// The calls that once went to the elevated helper. They run in DeviceHub itself.
internal static class ElevatedCalls
{
    // Telling the service who holds the fans needs no rights of its own.
    public static bool WithoutRights(string call) => call.Equals("gpu.fan.guard", StringComparison.OrdinalIgnoreCase);

    public static Reply Handle(string call, JsonElement root)
    {
        if (call.Equals("ping", StringComparison.OrdinalIgnoreCase))
            return Ok("pong");
        if (call.Equals("system.get", StringComparison.OrdinalIgnoreCase))
            return Ok(SystemSensors.Inventory());
        if (call.StartsWith("system.", StringComparison.OrdinalIgnoreCase))
            return Ok(SystemSensors.Section(call["system.".Length..]));
        if (call.Equals("cpu.temp", StringComparison.OrdinalIgnoreCase))
            return Ok(SystemSensors.CpuText());

        // A module that sets fans itself tells the service, which gives them back to the
        // card when DeviceHub ends without doing it.
        if (WithoutRights(call))
        {
            var auto = root.TryGetProperty("auto", out var autoEl) && autoEl.ValueKind == JsonValueKind.True;
            var index = root.TryGetProperty("index", out var indexEl) && indexEl.TryGetInt32(out var number) ? number : 0;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            return auto ? Done(ServiceClient.Free(index, name)) : Done(ServiceClient.Hold(index, name));
        }

        if (call.Equals("script.run", StringComparison.OrdinalIgnoreCase))
            return RunScript(
                root.TryGetProperty("name", out var nameEl2) ? nameEl2.GetString() : null,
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
        return new Reply { Error = "DeviceHub does not provide '" + call + "'." };
    }

    private static Reply Done(bool ok) =>
        ok ? Ok("ok") : new Reply { Error = "The DeviceHub Service does not watch the fans. They keep their speed if DeviceHub is killed." };

    private static Reply RunScript(string? name, string? id)
    {
        // Only scripts that came with DeviceHub, from its own folder.
        var file = Path.GetFileName(name ?? "");
        var path = Path.Combine(AppContext.BaseDirectory, "scripts", file);
        if (!file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return new Reply { Error = "Script " + file + " is not part of DeviceHub." };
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
            return new Reply { Error = "DeviceHub will not write " + Path.GetFileName(full) + "." };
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
}
