using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DeviceHub.Core;

public static class HostService
{
    public const string ProcessName = "DeviceHub.SystemHost";
    public const string MutexName = @"Global\DeviceHub.SystemHost";

    public static readonly string[] Calls =
    [
        "ping", "caps", "system.get", "system.cpu", "system.memory", "system.board", "system.os", "system.disks", "cpu.temp", "gpu.fan.set", "script.run", "file.write", "codeshell.start",
    ];

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeviceHub");

    public static string Inbox => Path.Combine(Folder, "host-in");
    public static string Outbox => Path.Combine(Folder, "host-out");
    public static string StatusPath => Path.Combine(Folder, "host-status.json");
    public static string InventoryPath => Path.Combine(Folder, "system-inventory.json");
    public static string CpuPath => Path.Combine(Folder, "cpu-package.txt");

    private static bool _started;

    public static bool IsAllowed(string? call) =>
        !string.IsNullOrWhiteSpace(call)
        && Calls.Contains(call.Trim(), StringComparer.OrdinalIgnoreCase);

    public static void EnsureRunning()
    {
        if (IsAlive())
            return;
        var name = Process.GetCurrentProcess().ProcessName;
        if (name.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)
            || name.Equals("DeviceHub.ModuleHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DeviceHub.UsbXpressHost", StringComparison.OrdinalIgnoreCase))
            return;
        var exe = ResolveExe();
        if (exe is null || _started)
            return;
        _started = true;
        try
        {
            Directory.CreateDirectory(Folder);
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Elevated SystemHost was not started");
        }
    }

    public static bool IsAlive()
    {
        try
        {
            if (Process.GetProcessesByName(ProcessName).Length > 0)
                return true;
            if (!File.Exists(StatusPath))
                return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(StatusPath));
            return doc.RootElement.TryGetProperty("updatedUtc", out var stamp)
                && stamp.TryGetInt64(out var unix)
                && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - unix < 4000;
        }
        catch
        {
            return false;
        }
    }

    public static string ReadInventoryJson()
    {
        EnsureRunning();
        if (TryPipe(Merge(0, "system.get", null), 2000) is { Ok: true, Body: { Length: > 0 } body })
            return body;
        try
        {
            if (File.Exists(InventoryPath))
                return File.ReadAllText(InventoryPath);
        }
        catch
        {
        }

        return "{}";
    }

    // "celsius unixMs" from the host, or null when no host answers.
    public static string? ReadCpuText()
    {
        if (TryPipe(Merge(0, "cpu.temp", null), 1000) is { Ok: true } reply)
            return reply.Body;
        try
        {
            return File.Exists(CpuPath) ? File.ReadAllText(CpuPath) : null;
        }
        catch
        {
            return null;
        }
    }

    public const string PipeName = "DeviceHub.SystemHost";
    private static long _pipeMissingUntil;

    // Current hosts answer on a named pipe. While none is listening (an older
    // host build, or none started yet) callers fall back for a few seconds
    // without waiting on the pipe again.
    private static HostReply? TryPipe(string payload, int replyTimeoutMs)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _pipeMissingUntil))
            return null;
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.InOut);
            client.Connect(300);
            client.Write(Encoding.UTF8.GetBytes(payload + "\n"));
            client.Flush();
            using var reader = new StreamReader(client, Encoding.UTF8);
            var read = reader.ReadLineAsync();
            if (!read.Wait(replyTimeoutMs) || string.IsNullOrWhiteSpace(read.Result))
                return new HostReply { Error = "SystemHost did not answer." };
            return JsonSerializer.Deserialize<HostReply>(read.Result) ?? new HostReply { Error = "Empty host reply." };
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Interlocked.Exchange(ref _pipeMissingUntil, Environment.TickCount64 + 10000);
            return null;
        }
    }

    // Only the wheel is forwarded: scrolling an elevated window is harmless, while
    // keys or clicks from the host could drive an admin console.
    public static bool TrySendWheel(int delta, bool horizontal) =>
        TryPipe(Merge(0, "input.wheel", new { delta, horizontal }), 500) is { Ok: true };

    public static bool TryFanSet(bool auto, int duty, out string error) =>
        TryFanSet(auto, duty, 0, null, out error);

    public static bool TryFanSet(bool auto, int duty, int index, string? name, out string error)
    {
        var reply = Invoke("gpu.fan.set", new { auto, duty, index, name });
        error = reply.Error ?? "";
        return reply.Ok;
    }

    public static bool TryRunScript(string name, string? id, out string error)
    {
        var reply = Invoke("script.run", new { name, id });
        error = reply.Error ?? "";
        return reply.Ok;
    }

    public static bool TryWriteFile(string path, string text, out string error)
    {
        var reply = Invoke("file.write", new { path, text });
        error = reply.Error ?? "";
        return reply.Ok;
    }

    public static HostReply Invoke(string call, object? args = null)
    {
        EnsureRunning();
        var seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (TryPipe(Merge(seq, call, args), 35000) is { } piped)
            return piped;
        try
        {
            Directory.CreateDirectory(Inbox);
            Directory.CreateDirectory(Outbox);
            var payload = Merge(seq, call, args);
            var request = Path.Combine(Inbox, seq + ".json");
            var reply = Path.Combine(Outbox, seq + ".json");
            File.WriteAllText(request, payload);
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(reply))
                {
                    var text = File.ReadAllText(reply);
                    try { File.Delete(reply); } catch { }
                    return JsonSerializer.Deserialize<HostReply>(text) ?? new HostReply { Seq = seq, Error = "Empty host reply." };
                }

                Thread.Sleep(40);
            }

            return new HostReply { Seq = seq, Error = "SystemHost did not answer " + call + "." };
        }
        catch (Exception ex)
        {
            return new HostReply { Seq = seq, Error = ex.Message };
        }
    }

    public static (bool Ok, byte[] Response, string? Message) Execute(string? call, byte[]? buffer)
    {
        if (!IsAllowed(call))
            return (false, [], "Host call '" + call + "' is not allowed.");
        if (call!.Equals("system.get", StringComparison.OrdinalIgnoreCase))
            return (true, Encoding.UTF8.GetBytes(ReadInventoryJson()), null);
        object? args = null;
        if (buffer is { Length: > 0 })
        {
            try { args = JsonSerializer.Deserialize<JsonElement>(buffer); }
            catch { args = new { text = Encoding.UTF8.GetString(buffer) }; }
        }

        var reply = Invoke(call, args);
        var body = string.IsNullOrWhiteSpace(reply.Body) ? reply.Error ?? "" : reply.Body;
        return (reply.Ok, Encoding.UTF8.GetBytes(body), reply.Error);
    }

    private static string Merge(long seq, string call, object? args)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", seq);
            writer.WriteString("call", call);
            if (args is JsonElement element && element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("seq") || property.NameEquals("call"))
                        continue;
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }
            else if (args is not null)
            {
                using var extra = JsonDocument.Parse(JsonSerializer.Serialize(args));
                foreach (var property in extra.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("seq") || property.NameEquals("call"))
                        continue;
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string? ResolveExe()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, ProcessName + ".exe");
        if (File.Exists(beside))
            return beside;
        var legacy = Path.Combine(AppContext.BaseDirectory, "DeviceHub.CpuHost.exe");
        return File.Exists(legacy) ? legacy : null;
    }
}

public sealed class HostReply
{
    public long Seq { get; set; }
    public bool Ok { get; set; }
    public int Status { get; set; }
    public string? Error { get; set; }
    public string? Body { get; set; }
}
